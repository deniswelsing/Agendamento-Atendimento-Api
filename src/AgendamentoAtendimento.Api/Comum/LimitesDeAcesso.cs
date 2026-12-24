using System.Globalization;
using System.Threading.RateLimiting;
using AgendamentoAtendimento.Infrastructure.Servicos;
using Microsoft.AspNetCore.RateLimiting;

namespace AgendamentoAtendimento.Api.Comum;

/// <summary>
/// Quantos pedidos uma mesma origem faz nas portas abertas: entrar, abrir conta e a página
/// pública. A origem é <see cref="EnderecoDoCliente.Chave"/>, então depende do proxy bem
/// configurado.
///
/// Os números são folgados de propósito: uma empresa inteira, ou um bairro na mesma
/// operadora de celular, sai por um IP só. `Limites:*` ajusta, e zero ou menos desliga.
/// A conta é por instância da Api.
/// </summary>
public static class LimitesDeAcesso
{
    /// <summary>Conferir ou definir senha: `Limites:EntrarPorMinuto`.</summary>
    public const string Entrar = "entrar";

    /// <summary>Abrir convite e a sessão do outro produto: `Limites:SessaoPorMinuto`.</summary>
    public const string Sessao = "sessao";

    /// <summary>Consultar a página pública: `Limites:PublicoPorMinuto`.</summary>
    public const string Publico = "publico";

    /// <summary>Marcar pela página pública, por empresa: `Limites:MarcacoesPorHora`.</summary>
    public const string Marcar = "marcar";

    /// <summary>Abrir a conta de uma empresa: `Limites:CadastrosPorHora`.</summary>
    public const string Cadastrar = "cadastrar";

    public static IServiceCollection AddLimitesDeAcesso(this IServiceCollection servicos, IConfiguration config)
    {
        servicos.AddSingleton(_ => new ProtecaoDeLogin(
            config.GetValue("Limites:TentativasPorConta", 10),
            config.GetValue("Limites:TentativasPorContaNoTotal", 60)));

        return servicos.AddRateLimiter(opcoes =>
        {
            opcoes.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            opcoes.OnRejected = async (contexto, ct) =>
            {
                var http = contexto.HttpContext;
                if (contexto.Lease.TryGetMetadata(MetadataName.RetryAfter, out var espera))
                {
                    http.Response.Headers.RetryAfter =
                        Math.Ceiling(espera.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                }
                await http.Response.WriteAsJsonAsync(MuitosPedidos, OpcoesJson.Padrao, ct);
            };

            Politica(Entrar, "Limites:EntrarPorMinuto", 20, TimeSpan.FromMinutes(1));
            Politica(Sessao, "Limites:SessaoPorMinuto", 120, TimeSpan.FromMinutes(1));
            Politica(Publico, "Limites:PublicoPorMinuto", 120, TimeSpan.FromMinutes(1));
            Politica(Cadastrar, "Limites:CadastrosPorHora", 20, TimeSpan.FromHours(1));
            // Por empresa, com o slug na forma em que a página é achada: escrevê-lo de outro
            // jeito não abre uma conta nova.
            Politica(Marcar, "Limites:MarcacoesPorHora", 10, TimeSpan.FromHours(1),
                http => PaginaPublicaService.NormalizarSlug(http.Request.RouteValues["slug"] as string ?? string.Empty));

            void Politica(string nome, string chave, int padrao, TimeSpan janela, Func<HttpContext, string>? alvo = null)
            {
                var limite = config.GetValue(chave, padrao);
                opcoes.AddPolicy(nome, http => limite <= 0
                    ? RateLimitPartition.GetNoLimiter(string.Empty)
                    : RateLimitPartition.GetFixedWindowLimiter(
                        $"{EnderecoDoCliente.Chave(http)}|{alvo?.Invoke(http)}",
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = limite, Window = janela }));
            }
        });
    }

    public static readonly ErroApi MuitosPedidos =
        new("Muitas tentativas em pouco tempo. Aguarde um pouco e tente de novo.", "MUITAS_TENTATIVAS");
}
