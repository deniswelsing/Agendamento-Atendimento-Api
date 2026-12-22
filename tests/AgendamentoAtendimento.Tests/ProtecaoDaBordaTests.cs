using System.Net;
using AgendamentoAtendimento.Api.Comum;
using AgendamentoAtendimento.Api.Controllers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AgendamentoAtendimento.Tests;

/// <summary>
/// De quem é a requisição e quantas ela pode fazer, pela tubulação de verdade: um servidor
/// numa porta livre com os mesmos middlewares da Api.
/// </summary>
public class ProtecaoDaBordaTests
{
    private static async Task<(WebApplication App, HttpClient Cliente)> SubirAsync(
        Dictionary<string, string?>? config = null, string? conexaoDe = null)
    {
        var construtor = WebApplication.CreateBuilder();
        construtor.Logging.ClearProviders();
        construtor.WebHost.UseUrls("http://127.0.0.1:0");
        construtor.Configuration.AddInMemoryCollection(config ?? new());

        construtor.Services.AddLimitesDeAcesso(construtor.Configuration);

        var app = construtor.Build();
        if (conexaoDe is not null)
        {
            app.Use((http, proximo) =>
            {
                http.Connection.RemoteIpAddress = IPAddress.Parse(conexaoDe);
                return proximo(http);
            });
        }
        app.UseProxyConfiavel(app.Configuration);
        app.UseRateLimiter();
        app.MapPost("/entrar", () => "ok").RequireRateLimiting(LimitesDeAcesso.Entrar);
        app.MapPost("/p/{slug}", () => "ok").RequireRateLimiting(LimitesDeAcesso.Marcar);
        app.MapGet("/ip", (HttpContext http) => EnderecoDoCliente.Ip(http));
        await app.StartAsync();
        return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static Task<HttpResponseMessage> Pedir(
        HttpClient cliente, string caminho, string? encaminhado = null, HttpMethod? metodo = null)
    {
        var pedido = new HttpRequestMessage(metodo ?? HttpMethod.Get, caminho);
        if (encaminhado is not null)
        {
            pedido.Headers.TryAddWithoutValidation("X-Forwarded-For", encaminhado);
        }
        return cliente.SendAsync(pedido);
    }

    private static async Task<string> IpVisto(string? conexaoDe, string? cabecalho, Dictionary<string, string?>? config = null)
    {
        var (app, cliente) = await SubirAsync(config, conexaoDe);
        await using (app)
        {
            return await (await Pedir(cliente, "/ip", cabecalho)).Content.ReadAsStringAsync();
        }
    }

    [Theory]
    // Proxy na mesma máquina ou na rede interna: vale o que ele escreveu, que é o último.
    [InlineData("127.0.0.1", "203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:172.18.0.2", "9.9.9.9, 203.0.113.7", "203.0.113.7")]
    // Direto da internet: o cabeçalho é do próprio cliente, e não vale nada.
    [InlineData("198.51.100.4", "203.0.113.7", "198.51.100.4")]
    [InlineData("127.0.0.1", "nao-e-ip", "127.0.0.1")]
    public async Task O_ip_so_vem_do_cabecalho_quando_o_proxy_e_confiavel(
        string conexao, string cabecalho, string esperado) =>
        Assert.Equal(esperado, await IpVisto(conexao, cabecalho));

    [Fact]
    public async Task Cabecalho_gigante_nao_vira_ip()
    {
        Assert.Equal("127.0.0.1", await IpVisto(null, new string('9', 300)));
    }

    [Fact]
    public async Task A_lista_configurada_substitui_a_padrao_e_os_saltos_contam()
    {
        var config = new Dictionary<string, string?>
        {
            ["Proxy:Confiaveis:0"] = "198.51.100.0/24",
            ["Proxy:Confiaveis:1"] = "10.0.0.5",
            ["Proxy:Saltos"] = "2",
        };

        Assert.Equal("203.0.113.7", await IpVisto("10.0.0.5", "8.8.8.8, 203.0.113.7, 198.51.100.4", config));
        Assert.Equal("10.0.0.6", await IpVisto("10.0.0.6", "203.0.113.7", config));
    }

    [Fact]
    public async Task Proxy_mal_escrito_para_a_subida_com_o_valor_na_mensagem()
    {
        var erro = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SubirAsync(new() { ["Proxy:Confiaveis:0"] = "meu-proxy" }));
        Assert.Contains("meu-proxy", erro.Message);
    }

    [Fact]
    public void Em_ipv6_a_chave_e_a_rede_e_nao_o_endereco()
    {
        static string Chave(string ip)
        {
            var http = new DefaultHttpContext();
            http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            return EnderecoDoCliente.Chave(http);
        }

        Assert.Equal(Chave("2001:db8:1:2::1"), Chave("2001:db8:1:2:ffff::9"));
        Assert.NotEqual(Chave("2001:db8:1:2::1"), Chave("2001:db8:1:3::1"));
        Assert.Equal("203.0.113.7", Chave("::ffff:203.0.113.7"));
    }

    [Fact]
    public async Task Passou_do_limite_responde_429_no_formato_da_api_e_so_para_aquela_origem()
    {
        var (app, cliente) = await SubirAsync(new() { ["Limites:EntrarPorMinuto"] = "3" });
        await using (app)
        {
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(HttpStatusCode.OK, (await Pedir(cliente, "/entrar", "203.0.113.7", HttpMethod.Post)).StatusCode);
            }

            // O trecho que o próprio cliente inventou antes do proxy não troca a origem.
            var recusa = await Pedir(cliente, "/entrar", "8.8.8.8, 203.0.113.7", HttpMethod.Post);
            Assert.Equal(HttpStatusCode.TooManyRequests, recusa.StatusCode);
            Assert.NotNull(recusa.Headers.RetryAfter);
            Assert.Contains("\"code\":\"MUITAS_TENTATIVAS\"", await recusa.Content.ReadAsStringAsync());

            Assert.Equal(HttpStatusCode.OK, (await Pedir(cliente, "/entrar", "203.0.113.8", HttpMethod.Post)).StatusCode);
        }
    }

    [Fact]
    public async Task Marcar_conta_por_empresa_e_escrever_o_slug_de_outro_jeito_nao_escapa()
    {
        var (app, cliente) = await SubirAsync(new() { ["Limites:MarcacoesPorHora"] = "1" });
        await using (app)
        {
            Assert.Equal(HttpStatusCode.OK, (await Pedir(cliente, "/p/minha-loja", null, HttpMethod.Post)).StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Pedir(cliente, "/p/Minha%20Loja", null, HttpMethod.Post)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Pedir(cliente, "/p/outra", null, HttpMethod.Post)).StatusCode);
        }
    }

    [Fact]
    public async Task Limite_zero_desliga()
    {
        var (app, cliente) = await SubirAsync(new() { ["Limites:MarcacoesPorHora"] = "0" });
        await using (app)
        {
            for (var i = 0; i < 15; i++)
            {
                Assert.Equal(HttpStatusCode.OK, (await Pedir(cliente, "/p/loja", null, HttpMethod.Post)).StatusCode);
            }
        }
    }

    [Fact]
    public void Insistir_do_mesmo_lugar_nao_tranca_a_conta_para_os_outros()
    {
        using var protecao = new ProtecaoDeLogin(porOrigem: 3, noTotal: 5);

        Assert.Equal(3, Enumerable.Range(0, 50).Count(_ => protecao.PodeTentar("ana@x.com", "a")));
        Assert.True(protecao.PodeTentar("ana@x.com", "b"));
        Assert.True(protecao.PodeTentar("bia@x.com", "a"));
        // O teto de todas as origens juntas.
        Assert.True(protecao.PodeTentar("ana@x.com", "c"));
        Assert.False(protecao.PodeTentar("ana@x.com", "d"));
    }

    /// <summary>O app e o painel tomam a recusa da renovação por sessão encerrada.</summary>
    [Fact]
    public void Renovar_a_sessao_nao_tem_limite_por_origem()
    {
        var acao = typeof(AuthController).GetMethod(nameof(AuthController.Refresh))!;

        Assert.NotEmpty(acao.GetCustomAttributes(typeof(DisableRateLimitingAttribute), false));
    }
}
