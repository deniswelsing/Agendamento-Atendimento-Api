using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using AgendamentoAtendimento.Api.Autenticacao;
using AgendamentoAtendimento.Api.Comum;
using AgendamentoAtendimento.Api.Controllers;
using AgendamentoAtendimento.Domain.Assinaturas;
using AgendamentoAtendimento.Infrastructure.Persistencia;
using AgendamentoAtendimento.Infrastructure.Servicos;
using AgendamentoAtendimento.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgendamentoAtendimento.Tests;

/// <summary>
/// O Paddle dos testes: guarda o que a Api pediu e responde o que o teste mandou, sem rede.
/// Pedido sem resposta combinada é erro do teste, e não silêncio.
/// </summary>
internal sealed class PaddleDeTeste : HttpMessageHandler
{
    public const string Segredo = "segredo-do-webhook";

    public static readonly string PlatinumMensal = Preco("platinummensal");
    public static readonly string PlatinumAnual = Preco("platinumanual");
    public static readonly string UltimateMensal = Preco("ultimatemensal");
    public static readonly string PessoaMensal = Preco("pessoamensal");
    public static readonly string PessoaAnual = Preco("pessoaanual");

    private readonly Queue<Func<HttpResponseMessage>> _respostas = new();

    /// <summary>
    /// `"POST transactions"` e o corpo, na ordem em que saíram. A consulta de uma assinatura de
    /// <see cref="Assinaturas"/> fica de fora: ela não muda nada.
    /// </summary>
    public List<(string Rota, string Corpo)> Pedidos { get; } = new();

    /// <summary>As assinaturas que o Paddle conhece, como estão agora.</summary>
    public Dictionary<string, string> Assinaturas { get; } = new();

    /// <summary>Roda enquanto o Paddle responde: é ali que outra pessoa mexe na mesma empresa.</summary>
    public Func<string, Task>? NoMeio { get; set; }

    public static IDictionary<string, string?> Chaves() => new Dictionary<string, string?>
    {
        ["Paddle:ApiKey"] = "chave",
        ["Paddle:ClientToken"] = "test_token",
        ["Paddle:WebhookSecret"] = Segredo,
        ["Paddle:Precos:PLATINUM:Mensal"] = PlatinumMensal,
        ["Paddle:Precos:PLATINUM:Anual"] = PlatinumAnual,
        ["Paddle:Precos:ULTIMATE:Mensal"] = UltimateMensal,
        ["Paddle:Precos:PESSOA_ADICIONAL:Mensal"] = PessoaMensal,
        ["Paddle:Precos:PESSOA_ADICIONAL:Anual"] = PessoaAnual,
        ["Web:BaseUrl"] = "https://painel.exemplo.com/",
    };

    public PaddleDeTeste Responder(string dados, HttpStatusCode status = HttpStatusCode.OK)
    {
        _respostas.Enqueue(() => new HttpResponseMessage(status)
        {
            Content = new StringContent(dados, Encoding.UTF8, "application/json"),
        });
        return this;
    }

    public PaddleDeTeste Recusar(string codigo) =>
        Responder("{\"error\":{\"code\":\"" + codigo + "\",\"detail\":\"x\"},\"meta\":{\"request_id\":\"r1\"}}",
            HttpStatusCode.BadRequest);

    public PaddleDeTeste Cair()
    {
        _respostas.Enqueue(() => throw new HttpRequestException("sem rede"));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage pedido, CancellationToken ct)
    {
        Assert.Equal("Bearer chave", pedido.Headers.Authorization!.ToString());
        var caminho = pedido.RequestUri!.AbsolutePath.TrimStart('/');
        if (pedido.Method == HttpMethod.Get
            && Assinaturas.TryGetValue(caminho.Replace("subscriptions/", ""), out var assinatura))
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Resposta(assinatura), Encoding.UTF8, "application/json"),
            };
        }

        Pedidos.Add((
            $"{pedido.Method} {caminho}",
            pedido.Content is null ? string.Empty : await pedido.Content.ReadAsStringAsync(ct)));
        if (NoMeio is { } noMeio)
        {
            await noMeio(Pedidos[^1].Rota);
        }

        Assert.True(_respostas.Count > 0, $"Sem resposta combinada para {Pedidos[^1].Rota}.");
        return _respostas.Dequeue()();
    }

    // ------------------------------------------------------------------------ montagem

    public AssinaturaController Controller(
        AppDbContext db, ContextoAtual contexto, CacheDeAssinatura? cache = null,
        IDictionary<string, string?>? config = null, CacheDeAcesso? acessos = null)
    {
        var configuracao = new ConfigurationBuilder()
            .AddInMemoryCollection(config ?? new Dictionary<string, string?>()).Build();
        var paddle = new ConfiguracaoDoPaddle(configuracao);
        var assinaturas = new AssinaturaService(db, cache);
        var compras = new ComprasNoPaddle(
            db, contexto, assinaturas,
            new ClientePaddle(new HttpClient(this, false), paddle, NullLogger<ClientePaddle>.Instance),
            paddle, NullLogger<ComprasNoPaddle>.Instance);
        return new AssinaturaController(
            db, assinaturas, configuracao, paddle, compras, acessos ?? new CacheDeAcesso())
        {
            ControllerContext = ContextoDoController.Com("*"),
        };
    }

    /// <summary>Entrega um aviso como o Paddle entrega: sem token, com a assinatura no cabeçalho.</summary>
    public async Task<IActionResult> EntregarAsync(
        AppDbContext db, ContextoAtual contexto, string corpo, string? cabecalho = null,
        CacheDeAssinatura? cache = null)
    {
        contexto.TenantId = null;
        var controller = Controller(db, contexto, cache, Chaves());
        var http = new DefaultHttpContext();
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(corpo));
        http.Request.Headers["Paddle-Signature"] =
            cabecalho ?? WebhookPaddle.Assinar(corpo, Segredo, DateTimeOffset.UtcNow);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        var resposta = await controller.ReceberWebhookPaddle(default);
        contexto.TenantId = 1;
        return resposta;
    }

    // --------------------------------------------------------------------- JSON do Paddle

    /// <summary>Um preço com o formato dos de verdade: `pri_` e 26 letras ou números.</summary>
    public static string Preco(string nome) => $"pri_{nome.PadRight(26, '0')}";

    /// <summary>O estado de uma assinatura, como vem num aviso e na resposta de uma troca.</summary>
    /// <param name="minuto">Os minutos separam um estado mais velho de um mais novo.</param>
    public static string Assinatura(
        string id, string status, int minuto, params (string Preco, int Quantidade)[] itens) => JsonSerializer.Serialize(new
    {
        id,
        status,
        customer_id = "ctm_1",
        currency_code = "USD",
        updated_at = Hora(minuto),
        next_billed_at = "2027-01-24T12:00:00Z",
        current_billing_period = new { starts_at = "2026-12-24T12:00:00Z", ends_at = "2027-01-24T12:00:00Z" },
        scheduled_change = (object?)null,
        items = itens.Select(i => new { price = new { id = i.Preco }, quantity = i.Quantidade }),
        management_urls = new { update_payment_method = "https://paddle/cartao", cancel = "https://paddle/cancelar" },
    });

    /// <summary>O aviso de que uma assinatura nasceu é o único que diz de que compra ela veio.</summary>
    public static string Nascida(string assinatura, string compra) =>
        assinatura.Replace("\"status\":", $"\"transaction_id\":\"{compra}\",\"status\":");

    public static string Aviso(string id, string tipo, string dados) =>
        "{\"event_id\":\"" + id + "\",\"event_type\":\"" + tipo + "\",\"occurred_at\":\"" + Hora(59)
        + "\",\"data\":" + dados + "}";

    /// <summary>A prévia de uma troca: o acerto de agora e quanto passa a ser cobrado por ciclo.</summary>
    public static string Previa(string porCiclo, string acao = "charge", string acerto = "0") => Resposta(
        "{\"currency_code\":\"USD\",\"next_billed_at\":\"2027-01-24T12:00:00Z\",\"update_summary\":{\"result\":"
        + "{\"action\":\"" + acao + "\",\"amount\":\"" + acerto + "\",\"currency_code\":\"USD\"}},"
        + "\"recurring_transaction_details\":{\"totals\":{\"subtotal\":\"" + porCiclo + "\",\"total\":\"" + porCiclo
        + "\",\"currency_code\":\"USD\"}}}");

    /// <summary>A resposta de uma chamada, com os dados dentro de `data`.</summary>
    public static string Resposta(string dados) => "{\"data\":" + dados + ",\"meta\":{\"request_id\":\"r1\"}}";

    public static string Hora(int minuto) =>
        new DateTimeOffset(2026, 12, 24, 12, minuto, 0, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture);
}
