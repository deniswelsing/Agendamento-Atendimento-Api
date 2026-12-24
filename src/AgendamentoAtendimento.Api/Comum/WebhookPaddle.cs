using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgendamentoAtendimento.Api.Comum;

/// <summary>
/// Um aviso do Paddle. Só dois assuntos interessam, e o que não é deles fica nulo: a
/// assinatura (o que ela é agora) e a cobrança que entrou.
/// </summary>
public sealed record EventoPaddle(
    string Id, string Tipo, AssinaturaPaddle? Assinatura, TransacaoPaddle? Cobranca)
{
    /// <summary>O aviso de que uma assinatura nasceu, o único que diz de que compra ela veio.</summary>
    public const string Nascimento = "subscription.created";

    /// <summary>A assinatura do Paddle de que o aviso fala.</summary>
    public string? AssinaturaId => Assinatura?.Id ?? Cobranca?.AssinaturaId;

    /// <summary>A transação paga que está por trás do aviso, quando ele a diz.</summary>
    public string? TransacaoId => Cobranca?.Id ?? Assinatura?.TransacaoDeOrigem;
}

/// <summary>
/// Conferência e leitura do webhook do Paddle Billing. Fica fora do controller para ser
/// testada sem HTTP.
/// </summary>
public static class WebhookPaddle
{
    /// <summary>Evento mais velho que isto é recusado: é assim que um replay não entra.</summary>
    public static readonly TimeSpan Tolerancia = TimeSpan.FromMinutes(5);

    /// <summary>
    /// `Paddle-Signature: ts=...;h1=...` — HMAC-SHA256 de `"{ts}:{corpo}"` com o segredo do
    /// webhook, comparado em tempo constante. Sem segredo configurado, nada é válido.
    /// </summary>
    public static bool AssinaturaValida(string? cabecalho, string corpo, string? segredo, DateTimeOffset agora)
    {
        if (string.IsNullOrWhiteSpace(cabecalho) || string.IsNullOrWhiteSpace(segredo))
        {
            return false;
        }

        string? ts = null;
        var assinaturas = new List<string>();
        foreach (var parte in cabecalho.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var igual = parte.IndexOf('=');
            if (igual <= 0)
            {
                continue;
            }

            var chave = parte[..igual];
            var valor = parte[(igual + 1)..];
            if (chave == "ts")
            {
                ts = valor;
            }
            else if (chave == "h1")
            {
                assinaturas.Add(valor);
            }
        }

        if (ts is null || assinaturas.Count == 0 ||
            !long.TryParse(ts, NumberStyles.Integer, CultureInfo.InvariantCulture, out var segundos))
        {
            return false;
        }

        // Em segundos, e não como data: um número absurdo não cabe em DateTimeOffset.
        var atual = agora.ToUnixTimeSeconds();
        var tolerancia = (long)Tolerancia.TotalSeconds;
        if (segundos < atual - tolerancia || segundos > atual + tolerancia)
        {
            return false;
        }

        var esperado = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(segredo), Encoding.UTF8.GetBytes($"{ts}:{corpo}"));

        return assinaturas.Any(h1 =>
        {
            try
            {
                return CryptographicOperations.FixedTimeEquals(esperado, Convert.FromHexString(h1));
            }
            catch (FormatException)
            {
                return false;
            }
        });
    }

    /// <summary>Monta o cabeçalho de assinatura — usado pelos testes e por quem simula o Paddle.</summary>
    public static string Assinar(string corpo, string segredo, DateTimeOffset quando)
    {
        var ts = quando.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(segredo), Encoding.UTF8.GetBytes($"{ts}:{corpo}"));
        return $"ts={ts};h1={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    /// <summary>Lê o aviso. Nulo quando não é um; assunto que a Api não usa vem só com o tipo.</summary>
    public static EventoPaddle? Ler(string corpo)
    {
        try
        {
            using var doc = JsonDocument.Parse(corpo);
            var id = Texto(doc.RootElement, "event_id");
            var tipo = Texto(doc.RootElement, "event_type");
            if (id is null || tipo is null)
            {
                return null;
            }

            var dados = doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object
                ? d.Clone() : (JsonElement?)null;
            return new EventoPaddle(
                id, tipo,
                tipo.StartsWith("subscription.", StringComparison.Ordinal) ? dados?.Deserialize<AssinaturaPaddle>() : null,
                tipo == "transaction.completed" ? dados?.Deserialize<TransacaoPaddle>() : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Texto(JsonElement objeto, string nome) =>
        objeto.ValueKind == JsonValueKind.Object && objeto.TryGetProperty(nome, out var v)
        && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;
}
