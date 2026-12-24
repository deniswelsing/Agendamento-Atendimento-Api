using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgendamentoAtendimento.Api.Comum;

// Os pedaços do JSON do Paddle que a Api usa. A assinatura e a transação têm a mesma forma na
// resposta de uma chamada e no `data` de um aviso, então são lidas pelos mesmos tipos.

/// <summary>Toda resposta do Paddle: ou vem `data`, ou vem `error`.</summary>
public sealed record RespostaPaddle<T>(
    [property: JsonPropertyName("data")] T? Dados,
    [property: JsonPropertyName("error")] ErroPaddle? Erro,
    [property: JsonPropertyName("meta")] MetaPaddle? Meta);

public sealed record ErroPaddle(
    [property: JsonPropertyName("code")] string? Codigo,
    [property: JsonPropertyName("detail")] string? Detalhe);

/// <summary>O número do pedido é o que o suporte do Paddle pede para achar uma falha.</summary>
public sealed record MetaPaddle([property: JsonPropertyName("request_id")] string? Pedido);

/// <summary>
/// `transaction_id` só vem no aviso de que a assinatura nasceu; `management_urls`, só na
/// consulta; e o resumo com o "daqui em diante", só na prévia de uma troca.
/// </summary>
public sealed record AssinaturaPaddle(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("customer_id")] string? ClienteId,
    [property: JsonPropertyName("currency_code")] string? Moeda,
    [property: JsonPropertyName("updated_at")] DateTimeOffset? AtualizadaEm,
    [property: JsonPropertyName("next_billed_at")] DateTimeOffset? ProximaCobranca,
    [property: JsonPropertyName("current_billing_period")] PeriodoPaddle? Periodo,
    [property: JsonPropertyName("scheduled_change")] MudancaPaddle? MudancaMarcada,
    [property: JsonPropertyName("items")] IReadOnlyList<ItemCobrado>? Itens,
    [property: JsonPropertyName("transaction_id")] string? TransacaoDeOrigem,
    [property: JsonPropertyName("management_urls")] PaginasPaddle? Paginas,
    [property: JsonPropertyName("update_summary")] ResumoPaddle? Resumo,
    [property: JsonPropertyName("recurring_transaction_details")] DetalhesPaddle? DaquiEmDiante);

/// <summary>
/// Em `status`, `draft` e `ready` ainda esperam o pagamento; `paid` e `completed` já o têm.
/// </summary>
public sealed record TransacaoPaddle(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("subscription_id")] string? AssinaturaId,
    [property: JsonPropertyName("billed_at")] DateTimeOffset? CobradaEm,
    [property: JsonPropertyName("checkout")] CheckoutPaddle? Checkout,
    [property: JsonPropertyName("details")] DetalhesPaddle? Detalhes);

public sealed record PeriodoPaddle(
    [property: JsonPropertyName("starts_at")] DateTimeOffset? Inicio,
    [property: JsonPropertyName("ends_at")] DateTimeOffset? Fim);

/// <summary>O que está marcado para acontecer na virada do ciclo: `cancel`, `pause` ou `resume`.</summary>
public sealed record MudancaPaddle([property: JsonPropertyName("action")] string? Acao);

public sealed record ItemCobrado(
    [property: JsonPropertyName("price")] PrecoPaddle? Preco,
    [property: JsonPropertyName("quantity")] int Quantidade);

public sealed record PrecoPaddle([property: JsonPropertyName("id")] string? Id);

/// <summary>
/// As páginas do Paddle para o cliente mexer na própria assinatura. Valem por pouco tempo e
/// dão acesso a quem tiver o endereço: não se guardam nem vão para o log.
/// </summary>
public sealed record PaginasPaddle(
    [property: JsonPropertyName("update_payment_method")] string? TrocarCartao,
    [property: JsonPropertyName("cancel")] string? Cancelar);

public sealed record CheckoutPaddle([property: JsonPropertyName("url")] string? Url);

public sealed record DetalhesPaddle([property: JsonPropertyName("totals")] TotaisPaddle? Totais);

public sealed record TotaisPaddle(
    [property: JsonPropertyName("subtotal")] string? SemImposto,
    [property: JsonPropertyName("total")] string? Total,
    [property: JsonPropertyName("grand_total")] string? Cobrado,
    [property: JsonPropertyName("currency_code")] string? Moeda);

/// <summary>O acerto de uma troca: `charge` cobra agora, `credit` fica de crédito.</summary>
public sealed record ResumoPaddle([property: JsonPropertyName("result")] AcertoPaddle? Resultado);

public sealed record AcertoPaddle(
    [property: JsonPropertyName("action")] string? Acao,
    [property: JsonPropertyName("amount")] string? Valor,
    [property: JsonPropertyName("currency_code")] string? Moeda);

public static class DinheiroDoPaddle
{
    /// <summary>
    /// O Paddle manda o valor como texto, na menor unidade da moeda: "9900" é US$ 99,00, e
    /// "9900" em iene é 9900, porque iene não tem centavo.
    /// </summary>
    public static decimal? Ler(string? naMenorUnidade, string? moeda) =>
        !decimal.TryParse(naMenorUnidade, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var valor)
            ? null
            : moeda is "JPY" or "KRW" or "CLP" or "VND" ? valor : valor / 100m;
}
