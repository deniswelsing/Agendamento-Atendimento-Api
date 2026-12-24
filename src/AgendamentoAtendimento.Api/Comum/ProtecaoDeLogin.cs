using System.Threading.RateLimiting;
using AgendamentoAtendimento.Domain.Usuarios;
using AgendamentoAtendimento.Infrastructure.Seguranca;

namespace AgendamentoAtendimento.Api.Comum;

/// <summary>
/// O que cerca a conferência de senha, além do limite por origem.
///
/// Por conta: a mesma origem insiste poucas vezes no mesmo e-mail, e todas as origens juntas
/// têm um teto bem maior — baixo, ele deixaria um estranho trancar a conta de alguém sozinho.
///
/// Por processador: conferir senha é caro de propósito e ocupa um núcleo inteiro. Só metade
/// dos núcleos faz isso ao mesmo tempo; o resto da Api continua respondendo.
/// </summary>
public sealed class ProtecaoDeLogin : IDisposable
{
    private static readonly TimeSpan Janela = TimeSpan.FromMinutes(15);

    private readonly PartitionedRateLimiter<string> _porOrigem;
    private readonly PartitionedRateLimiter<string> _noTotal;
    private readonly SemaphoreSlim _vagas = new(Math.Max(1, Environment.ProcessorCount / 2));

    public ProtecaoDeLogin(int porOrigem = 10, int noTotal = 60)
    {
        _porOrigem = Limitador(porOrigem);
        _noTotal = Limitador(noTotal);
    }

    /// <summary>
    /// Conta uma tentativa nesta conta. Recusada pela origem não gasta o teto geral: quem
    /// insiste do mesmo lugar não tranca o dono da conta em outro.
    /// </summary>
    public bool PodeTentar(string email, string origem)
    {
        using var daOrigem = _porOrigem.AttemptAcquire($"{origem}|{email}");
        if (!daOrigem.IsAcquired)
        {
            return false;
        }

        using var total = _noTotal.AttemptAcquire(email);
        return total.IsAcquired;
    }

    /// <summary>
    /// Quais candidatos têm esta senha. Sem candidato (o e-mail não existe) confere contra um
    /// hash de ninguém: responder mais rápido diria quais e-mails têm conta.
    /// </summary>
    public async Task<IReadOnlyList<Usuario>> QuemConfereAsync(
        IReadOnlyList<Usuario> candidatos, string senha, CancellationToken ct)
    {
        await _vagas.WaitAsync(ct);
        try
        {
            var comSenha = candidatos.Where(u => !string.IsNullOrWhiteSpace(u.SenhaHash)).ToList();
            if (comSenha.Count == 0)
            {
                HashSenha.Confere(senha, HashSenha.DeNinguem);
                return Array.Empty<Usuario>();
            }

            var conferem = new List<Usuario>();
            foreach (var usuario in comSenha)
            {
                // Quem desistiu de esperar não segura a vaga dos outros.
                ct.ThrowIfCancellationRequested();
                if (HashSenha.Confere(senha, usuario.SenhaHash))
                {
                    conferem.Add(usuario);
                }
            }

            return conferem;
        }
        finally
        {
            _vagas.Release();
        }
    }

    /// <summary>O hash de uma senha nova custa o mesmo que conferir uma: espera a mesma vaga.</summary>
    public async Task<string> GerarHashAsync(string senha, CancellationToken ct)
    {
        await _vagas.WaitAsync(ct);
        try
        {
            return HashSenha.Gerar(senha);
        }
        finally
        {
            _vagas.Release();
        }
    }

    public void Dispose()
    {
        _porOrigem.Dispose();
        _noTotal.Dispose();
        _vagas.Dispose();
    }

    private static PartitionedRateLimiter<string> Limitador(int limite) =>
        PartitionedRateLimiter.Create<string, string>(chave => limite <= 0
            ? RateLimitPartition.GetNoLimiter(string.Empty)
            : RateLimitPartition.GetFixedWindowLimiter(
                chave, _ => new FixedWindowRateLimiterOptions { PermitLimit = limite, Window = Janela }));
}
