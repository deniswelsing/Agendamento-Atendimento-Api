using Microsoft.EntityFrameworkCore;

namespace AgendamentoAtendimento.Infrastructure.Persistencia;

public static class SessoesDoTime
{
    /// <summary>
    /// Quem sai do time sai de todos os aparelhos: sem revogar, reativar a pessoa meses
    /// depois devolvia a vida às sessões antigas. Grava junto com o SaveChanges de quem chama.
    /// </summary>
    public static async Task RevogarSessoesAsync(
        this AppDbContext db, IReadOnlyCollection<long> usuarios, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var agora = DateTimeOffset.UtcNow;
        var abertas = await db.RefreshTokens
            .Where(t => usuarios.Contains(t.UsuarioId) && t.RevogadoEm == null && t.ExpiraEm > agora)
            .ToListAsync(ct);
        foreach (var sessao in abertas)
        {
            sessao.RevogadoEm = agora;
        }
    }
}
