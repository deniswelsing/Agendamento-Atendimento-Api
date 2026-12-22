using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.HttpOverrides;
using IPNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;

namespace AgendamentoAtendimento.Api.Comum;

/// <summary>
/// De quem é a requisição. `X-Forwarded-For` é um cabeçalho como outro qualquer: só vale
/// quando quem o entregou é um proxy confiável, e só o trecho que esse proxy escreveu. É o
/// middleware do ASP.NET que faz a conta e deixa o resultado em
/// <see cref="ConnectionInfo.RemoteIpAddress"/>; daqui em diante ninguém lê o cabeçalho.
///
/// `Proxy:Confiaveis` lista IPs ou faixas (CIDR). Sem ela valem o próprio servidor e as
/// redes privadas, que é onde fica o proxy na mesma máquina, no Docker ou atrás de um
/// balanceador interno; quem chega direto da internet nunca está nelas. `Proxy:Saltos` é
/// quantos proxies há em fila (padrão 1).
/// </summary>
public static class EnderecoDoCliente
{
    private static readonly string[] ConfiaveisPorPadrao =
    {
        "127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7",
    };

    public static IApplicationBuilder UseProxyConfiavel(this IApplicationBuilder app, IConfiguration config)
    {
        var opcoes = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor,
            ForwardLimit = Math.Max(1, config.GetValue("Proxy:Saltos", 1)),
        };
        opcoes.KnownNetworks.Clear();
        opcoes.KnownProxies.Clear();

        var confiaveis = config.GetSection("Proxy:Confiaveis").Get<string[]>() is { Length: > 0 } lista
            ? lista
            : ConfiaveisPorPadrao;
        foreach (var texto in confiaveis.Select(c => c.Trim()).Where(c => c.Length > 0))
        {
            if (IPAddress.TryParse(texto, out var ip))
            {
                opcoes.KnownProxies.Add(ip);
            }
            else if (IPNetwork.TryParse(texto, out var rede))
            {
                opcoes.KnownNetworks.Add(rede);
            }
            else
            {
                throw new InvalidOperationException(
                    $"Proxy:Confiaveis tem um valor que não é IP nem faixa CIDR: '{texto}'.");
            }
        }

        app.UseForwardedHeaders(opcoes);

        // Proxy fora da lista: todos os clientes passam a ter o IP dele e dividem os limites.
        // Isso não dá erro nenhum, então ao menos o log diz — uma vez só, porque o cabeçalho
        // também pode ser invenção de quem chama direto.
        var log = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Proxy");
        var avisado = 0;
        return app.Use((http, proximo) =>
        {
            if (avisado == 0
                && http.Request.Headers.ContainsKey(ForwardedHeadersDefaults.XForwardedForHeaderName)
                && !http.Request.Headers.ContainsKey(ForwardedHeadersDefaults.XOriginalForHeaderName)
                && Interlocked.Exchange(ref avisado, 1) == 0)
            {
                log.LogWarning(
                    "Chegou X-Forwarded-For de {Ip}, que não está em Proxy:Confiaveis: o cabeçalho foi "
                    + "ignorado. Se este é o seu proxy, inclua-o lá, ou todos os clientes dividirão o "
                    + "mesmo limite de acesso.", Ip(http));
            }
            return proximo(http);
        });
    }

    /// <summary>O IP de quem chamou, para a trilha. Cabe sempre na coluna (64).</summary>
    public static string? Ip(HttpContext http) => Normalizado(http)?.ToString();

    /// <summary>
    /// A chave de quem chamou nos limites. Em IPv6 é a rede /64: uma única conexão
    /// doméstica tem bilhões de endereços dentro dela.
    /// </summary>
    public static string Chave(HttpContext http)
    {
        var ip = Normalizado(http);
        if (ip is null)
        {
            return "?";
        }

        return ip.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(ip.GetAddressBytes(), 0, 8)
            : ip.ToString();
    }

    private static IPAddress? Normalizado(HttpContext http)
    {
        var ip = http.Connection.RemoteIpAddress;
        return ip is { IsIPv4MappedToIPv6: true } ? ip.MapToIPv4() : ip;
    }
}
