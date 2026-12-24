using System.Text.RegularExpressions;
using AgendamentoAtendimento.Domain.Assinaturas;

namespace AgendamentoAtendimento.Api.Comum;

/// <summary>
/// As chaves e os preços do Paddle, de `Paddle:*`. Lê a configuração a cada pergunta, então
/// trocar uma chave não pede para subir a Api de novo.
/// </summary>
public sealed partial class ConfiguracaoDoPaddle
{
    private readonly IConfiguration _config;

    public ConfiguracaoDoPaddle(IConfiguration config) => _config = config;

    public string ApiBase => Texto("Paddle:ApiBase") ?? "https://api.paddle.com";

    public string? ApiKey => Texto("Paddle:ApiKey");

    public string? SegredoDoWebhook => Texto("Paddle:WebhookSecret");

    /// <summary>Token de navegador: é público, e só serve para abrir a tela de pagamento.</summary>
    public string? TokenDoCliente => Texto("Paddle:ClientToken");

    /// <summary>
    /// Dá para vender? Sem o segredo do webhook a compra seria paga e nunca aplicada, e sem o
    /// token do navegador a tela de pagamento não abre: nos dois casos o certo é não cobrar.
    /// </summary>
    public bool Completa => ApiKey is not null && SegredoDoWebhook is not null && TokenDoCliente is not null;

    /// <summary>O token de teste começa com `test_`; o Paddle.js precisa saber qual ambiente é.</summary>
    public string Ambiente =>
        TokenDoCliente?.StartsWith("test_", StringComparison.Ordinal) == true ? "sandbox" : "production";

    /// <summary>
    /// A página do painel que abre o pagamento. Nula, o Paddle usa a que está configurada na
    /// conta como link de pagamento padrão.
    /// </summary>
    public string? PaginaDePagamento
    {
        get
        {
            var site = Texto("Web:BaseUrl") ?? Texto("PaginaPublica:BaseUrl");
            return site is null ? null : $"{site.TrimEnd('/')}/pagamento";
        }
    }

    /// <summary>
    /// O preço do plano no Paddle: `Paddle:Precos:{CODIGO}:{Mensal|Anual}`, e na falta dele o
    /// da tabela de planos. Publicar um preço vira trocar uma variável, sem mexer no banco.
    /// </summary>
    public string? PrecoDoPlano(Plano plano, CicloCobranca ciclo)
    {
        ArgumentNullException.ThrowIfNull(plano);
        return Publicado(_config[$"Paddle:Precos:{plano.Codigo}:{ciclo}"])
            ?? Publicado(ciclo == CicloCobranca.Mensal ? plano.PaddlePriceIdMensal : plano.PaddlePriceIdAnual);
    }

    /// <summary>
    /// Cada pessoa além das que o plano inclui: `Paddle:Precos:PESSOA_ADICIONAL:{Mensal|Anual}`.
    /// É um preço só, para todos os planos.
    /// </summary>
    public string? PrecoDaPessoaAdicional(CicloCobranca ciclo) =>
        Publicado(_config[$"Paddle:Precos:PESSOA_ADICIONAL:{ciclo}"]);

    /// <summary>
    /// O seed grava `pri_platinum_mensal` e parecidos, que são só a marca de onde o número
    /// entra. Um id de verdade tem sempre este formato; o resto conta como não publicado.
    /// </summary>
    private static string? Publicado(string? id) =>
        id is not null && IdDePreco().IsMatch(id.Trim()) ? id.Trim() : null;

    [GeneratedRegex("^pri_[a-z0-9]{26}$")]
    private static partial Regex IdDePreco();

    private string? Texto(string chave) =>
        _config[chave] is { } valor && !string.IsNullOrWhiteSpace(valor) ? valor.Trim() : null;
}
