using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgendamentoAtendimento.Api.Comum;

/// <summary>Um item a cobrar: o preço publicado no Paddle e quantos.</summary>
public sealed record ItemPaddle(
    [property: JsonPropertyName("price_id")] string PrecoId,
    [property: JsonPropertyName("quantity")] int Quantidade);

/// <summary>
/// As poucas chamadas que a Api faz ao Paddle Billing. Só conversa: quem decide plano, preço e
/// quantidade é <see cref="ComprasNoPaddle"/>.
/// </summary>
public sealed class ClientePaddle
{
    /// <summary>
    /// O que foi pedido não existe na conta desta chave. Separado das outras recusas porque é a
    /// única que responde alguma coisa: as outras só dizem que não deu para perguntar.
    /// </summary>
    public const string NaoAchou = "PADDLE_NAO_ACHOU";

    /// <summary>
    /// Folgado porque trocar de plano cobra a diferença na hora: a resposta só vem depois de o
    /// banco do cliente responder.
    /// </summary>
    private static readonly TimeSpan Espera = TimeSpan.FromSeconds(40);

    private static readonly JsonSerializerOptions SemNulos =
        new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly HttpClient _http;
    private readonly ConfiguracaoDoPaddle _config;
    private readonly ILogger<ClientePaddle> _log;

    public ClientePaddle(HttpClient http, ConfiguracaoDoPaddle config, ILogger<ClientePaddle> log)
    {
        _http = http;
        _http.Timeout = Espera;
        _config = config;
        _log = log;
    }

    /// <summary>
    /// Uma compra nova. Vai sem o nome e sem o e-mail de quem compra, de propósito: a pessoa
    /// os informa na tela do Paddle, e a Api não manda dado pessoal de ninguém para fora. O
    /// número da empresa vai só para quem olha o painel do Paddle saber de quem é a compra.
    ///
    /// A moeda vai dita: a tabela de planos é em dólar, e sem isso o Paddle poderia escolher a
    /// do país de quem compra.
    /// </summary>
    public Task<TransacaoPaddle> CriarTransacaoAsync(
        IReadOnlyList<ItemPaddle> itens, long tenantId, string? paginaDePagamento, CancellationToken ct) =>
        EnviarAsync<TransacaoPaddle>(HttpMethod.Post, "transactions", new
        {
            items = itens,
            currency_code = "USD",
            custom_data = new { tenant_id = tenantId.ToString(CultureInfo.InvariantCulture) },
            checkout = paginaDePagamento is null ? null : new { url = paginaDePagamento },
        }, ct);

    public Task<TransacaoPaddle> ObterTransacaoAsync(string transacaoId, CancellationToken ct) =>
        EnviarAsync<TransacaoPaddle>(HttpMethod.Get, CaminhoDaTransacao(transacaoId), null, ct);

    /// <summary>O link de pagar deixa de cobrar. Só vale para a que ninguém pagou ainda.</summary>
    public Task CancelarTransacaoAsync(string transacaoId, CancellationToken ct) =>
        EnviarAsync<TransacaoPaddle>(
            HttpMethod.Patch, CaminhoDaTransacao(transacaoId), new { status = "canceled" }, ct);

    public Task<AssinaturaPaddle> ObterAssinaturaAsync(string assinaturaId, CancellationToken ct) =>
        EnviarAsync<AssinaturaPaddle>(HttpMethod.Get, Caminho(assinaturaId), null, ct);

    /// <summary>O que a troca cobraria ou devolveria agora, sem mudar nada.</summary>
    public Task<AssinaturaPaddle> PreverTrocaAsync(
        string assinaturaId, IReadOnlyList<ItemPaddle> itens, CancellationToken ct) =>
        EnviarAsync<AssinaturaPaddle>(
            HttpMethod.Patch, $"{Caminho(assinaturaId)}/preview", Troca(itens), ct);

    /// <summary>
    /// Troca o que a assinatura cobra e acerta a diferença na hora. Cartão recusado não muda
    /// nada: o Paddle só confirma depois de receber.
    /// </summary>
    public Task<AssinaturaPaddle> TrocarAsync(
        string assinaturaId, IReadOnlyList<ItemPaddle> itens, CancellationToken ct) =>
        EnviarAsync<AssinaturaPaddle>(HttpMethod.Patch, Caminho(assinaturaId), Troca(itens), ct);

    /// <summary>Tira o cancelamento marcado para o fim do ciclo.</summary>
    public Task<AssinaturaPaddle> ContinuarAsync(string assinaturaId, CancellationToken ct) =>
        EnviarAsync<AssinaturaPaddle>(
            HttpMethod.Patch, Caminho(assinaturaId), new JsonObject { ["scheduled_change"] = null }, ct);

    public Task CancelarAgoraAsync(string assinaturaId, CancellationToken ct) =>
        EnviarAsync<AssinaturaPaddle>(
            HttpMethod.Post, $"{Caminho(assinaturaId)}/cancel", new { effective_from = "immediately" }, ct);

    private static string Caminho(string assinaturaId) =>
        $"subscriptions/{Uri.EscapeDataString(assinaturaId)}";

    private static string CaminhoDaTransacao(string transacaoId) =>
        $"transactions/{Uri.EscapeDataString(transacaoId)}";

    /// <summary>Vão todos os itens, e não só o que mudou: o que falta na lista sai da assinatura.</summary>
    private static object Troca(IReadOnlyList<ItemPaddle> itens) => new
    {
        items = itens,
        proration_billing_mode = "prorated_immediately",
        on_payment_failure = "prevent_change",
    };

    private async Task<T> EnviarAsync<T>(HttpMethod metodo, string caminho, object? corpo, CancellationToken ct)
        where T : class
    {
        using var pedido = new HttpRequestMessage(metodo, $"{_config.ApiBase.TrimEnd('/')}/{caminho}");
        pedido.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.ApiKey);
        pedido.Headers.Add("Paddle-Version", "1");
        if (corpo is not null)
        {
            pedido.Content = JsonContent.Create(corpo, corpo.GetType(), options: SemNulos);
        }

        RespostaPaddle<T>? resposta;
        int status;
        try
        {
            using var recebida = await _http.SendAsync(pedido, ct);
            status = (int)recebida.StatusCode;
            resposta = await recebida.Content.ReadFromJsonAsync<RespostaPaddle<T>>(ct);
        }
        catch (Exception ex) when (
            ex is HttpRequestException or JsonException or NotSupportedException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _log.LogError(ex, "Sem resposta do Paddle em {Metodo} {Caminho}.", metodo, caminho);
            throw new RegraDeNegocioException(
                "O sistema de pagamento não respondeu agora. Tente de novo em instantes.",
                "PADDLE_FORA_DO_AR");
        }

        if (resposta is { Erro: null, Dados: { } dados })
        {
            return dados;
        }

        _log.LogError(
            "O Paddle recusou {Metodo} {Caminho} com {Status}: {Codigo}, {Detalhe}. Pedido {Pedido}.",
            metodo, caminho, status, resposta?.Erro?.Codigo, resposta?.Erro?.Detalhe, resposta?.Meta?.Pedido);
        throw Recusa(resposta?.Erro?.Codigo);
    }

    private static RegraDeNegocioException Recusa(string? codigo) => codigo switch
    {
        "subscription_payment_declined" => new RegraDeNegocioException(
            "O pagamento foi recusado e nada mudou. Confira o cartão e tente de novo.",
            "PAGAMENTO_RECUSADO"),
        _ when codigo?.StartsWith("subscription_locked", StringComparison.Ordinal) == true =>
            new RegraDeNegocioException(
                "A assinatura está sendo renovada agora. Tente de novo daqui a pouco.",
                "ASSINATURA_OCUPADA"),
        "not_found" => new RegraDeNegocioException(
            "O sistema de pagamento não encontrou essa cobrança. Fale com a gente.", NaoAchou),
        _ => new RegraDeNegocioException(
            "O sistema de pagamento não aceitou o pedido. Nada foi cobrado.", "PADDLE_RECUSOU"),
    };
}
