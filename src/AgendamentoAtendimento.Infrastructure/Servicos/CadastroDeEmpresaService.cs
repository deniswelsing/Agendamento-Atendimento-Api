using AgendamentoAtendimento.Domain.Agenda;
using AgendamentoAtendimento.Domain.Assinaturas;
using AgendamentoAtendimento.Domain.MultiTenancy;
using AgendamentoAtendimento.Domain.Usuarios;
using AgendamentoAtendimento.Infrastructure.Persistencia;
using AgendamentoAtendimento.Infrastructure.Persistencia.Seed;
using AgendamentoAtendimento.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AgendamentoAtendimento.Infrastructure.Servicos;

/// <summary>
/// O que a pessoa informa para abrir a conta. A senha já chega em hash, e `JaConferidas` são
/// as contas deste e-mail em que quem chama viu que a senha não é a mesma.
/// </summary>
public sealed record NovaEmpresa(
    string Empresa, string Nome, string Email, string SenhaHash, IReadOnlyList<long> JaConferidas,
    string? FusoHorario = null);

/// <summary>
/// Abre a conta de uma empresa pelo site, sem ninguém da plataforma no meio: a empresa, os
/// perfis, quem criou (administrador, e atendendo), o horário, as formas de recebimento e a
/// assinatura do plano de entrada. Vale tudo junto ou não vale nada.
///
/// A conta nasce sempre no plano de entrada. Plano pago é compra: a pessoa paga já de dentro,
/// e quem troca o plano é o aviso do gateway, como em qualquer outra compra.
/// </summary>
public class CadastroDeEmpresaService
{
    /// <summary>
    /// Quantas contas um e-mail tem quando deixa de poder abrir outra. Entrar confere a senha
    /// em todas, uma conta cara por conta: sem teto, um estranho abriria centenas com o e-mail
    /// de alguém, e cada tentativa de entrar ocuparia o servidor por muitos segundos.
    /// </summary>
    public const int MaximoPorEmail = 5;

    /// <summary>Deixa espaço para o número que separa empresas de mesmo nome.</summary>
    private const int TamanhoDoEndereco = 50;

    private readonly AppDbContext _db;
    private readonly ContextoAtual _contexto;

    public CadastroDeEmpresaService(AppDbContext db, ContextoAtual contexto)
    {
        _db = db;
        _contexto = contexto;
    }

    /// <summary>
    /// As contas que entram com este e-mail (em minúsculas), em todas as empresas. Empresa
    /// desativada não conta, e o mesmo e-mail numa outra, ativa, conta.
    /// </summary>
    public static IQueryable<Usuario> ContasDoEmail(AppDbContext db, string email)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.Usuarios.IgnoreQueryFilters()
            .Where(u => u.Email.ToLower() == email && u.Ativo && !u.Excluido)
            .Where(u => !db.Tenants.Any(t => t.Id == u.TenantId && !t.Ativo));
    }

    /// <summary>
    /// Devolve a empresa e a pessoa, com o perfil carregado, e o contexto já nela. Nulo quando
    /// nasceu outra conta com este e-mail depois da conferência: o clique duplo e o reenvio
    /// chegam juntos, e quem chama confere de novo.
    /// </summary>
    public async Task<(Tenant Empresa, Usuario Dono)?> AbrirAsync(NovaEmpresa nova, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(nova);

        var plano = await _db.Planos.Where(p => p.Ativo && !p.IsCustom).OrderBy(p => p.Ordem)
            .FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("Não há plano ativo para a empresa nascer nele.");

        await using var trava = await _db.TravarCadastroAsync(ct);
        if (await ContasDoEmail(_db, nova.Email).AnyAsync(u => !nova.JaConferidas.Contains(u.Id), ct))
        {
            return null;
        }

        var empresa = new Tenant
        {
            Slug = await EnderecoLivreAsync(nova.Empresa, ct),
            NomeEmpresa = nova.Empresa,
            FusoHorario = FusoDe(nova.FusoHorario),
        };
        _db.Tenants.Add(empresa);
        await _db.SaveChangesAsync(ct);

        empresa.ReferenciaExterna = $"tenant-{empresa.Id}";
        _contexto.IgnorarFiltroDeTenant = false;
        _contexto.AssumirTenant(empresa.Id, empresa.Slug);

        var perfis = EmpresaPadrao.Perfis();
        _db.Perfis.AddRange(perfis);
        await _db.SaveChangesAsync(ct);

        var administrador = perfis.First(p => p.Administrador);
        var dono = new Usuario
        {
            Nome = nova.Nome,
            Email = nova.Email,
            SenhaHash = nova.SenhaHash,
            PerfilId = administrador.Id,
            Perfil = administrador,
        };
        _db.Usuarios.Add(dono);

        var semana = EmpresaPadrao.Funcionamento();
        _db.HorariosFuncionamento.AddRange(semana);
        foreach (var dia in semana)
        {
            if (Expediente.De(dia) is { } expediente)
            {
                var jornada = new HorarioStaff { Usuario = dono, DiaDaSemana = dia.DiaDaSemana };
                expediente.AplicarEm(jornada);
                _db.HorariosStaff.Add(jornada);
            }
        }

        _db.FormasPagamento.AddRange(EmpresaPadrao.FormasDePagamento());
        _db.Assinaturas.Add(AssinaturaDeEntrada(empresa.Id, plano));

        await _db.SaveChangesAsync(ct);
        await trava.ConfirmarAsync(ct);

        return (empresa, dono);
    }

    /// <summary>
    /// O plano de entrada gratuito libera na hora. Se um dia ele passar a ser pago, a conta
    /// nasce pendente: entra, vê os planos e só usa depois de pagar.
    /// </summary>
    private static Assinatura AssinaturaDeEntrada(long tenantId, Plano plano)
    {
        var assinatura = new Assinatura
        {
            TenantId = tenantId,
            PlanoId = plano.Id,
            Gateway = GatewayPagamento.Manual,
            Status = plano.Gratuito ? StatusAssinatura.Ativa : StatusAssinatura.Pendente,
            AssentosContratados = plano.UsuariosIncluidos,
        };
        // Como toda assinatura da suíte, vale para os dois produtos.
        foreach (var produto in Produtos.Todos)
        {
            assinatura.Produtos.Add(new AssinaturaProduto { ProdutoChave = produto });
        }

        return assinatura;
    }

    /// <summary>
    /// O endereço da empresa, tirado do nome: "Studio Ana" vira `studio-ana`, e a segunda com
    /// esse nome, `studio-ana-2`. Chamar com a trava do cadastro na mão.
    /// </summary>
    private async Task<string> EnderecoLivreAsync(string nome, CancellationToken ct)
    {
        var raiz = PaginaPublicaService.NormalizarSlug(nome);
        if (raiz.Length > TamanhoDoEndereco)
        {
            raiz = raiz[..TamanhoDoEndereco].TrimEnd('-');
        }
        if (raiz.Length < 3)
        {
            // Nome só com símbolos, ou curto demais para ser endereço da página pública.
            raiz = raiz.Length == 0 ? "empresa" : $"empresa-{raiz}";
        }

        // O endereço também é a sugestão da página pública, que pode já ser de outra empresa.
        var comecaIgual = $"{raiz}-";
        var usados = await _db.Tenants
            .Where(t => t.Slug == raiz || t.Slug.StartsWith(comecaIgual)).Select(t => t.Slug)
            .Union(_db.PaginasPublicas.IgnoreQueryFilters()
                .Where(p => p.Slug == raiz || p.Slug.StartsWith(comecaIgual)).Select(p => p.Slug))
            .ToListAsync(ct);

        var ocupados = usados.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var endereco = raiz;
        for (var n = 2; ocupados.Contains(endereco); n++)
        {
            endereco = $"{raiz}-{n}";
        }

        return endereco;
    }

    /// <summary>
    /// O fuso do aparelho de quem abriu a conta: é dele que saem "hoje" e o horário da agenda.
    /// Navegador que esconde a localização responde UTC, e três horas a menos numa agenda é um
    /// erro que ninguém percebe na hora: aí vale o padrão, como para um fuso que não existe.
    /// </summary>
    private static string FusoDe(string? informado)
    {
        var fuso = informado?.Trim() ?? string.Empty;
        var ehDeUmLugar = fuso.Length is > 0 and <= 60 && fuso.Contains('/')
            && !fuso.StartsWith("Etc/", StringComparison.OrdinalIgnoreCase);

        return ehDeUmLugar && TimeZoneInfo.TryFindSystemTimeZoneById(fuso, out _)
            ? fuso
            : RelogioDoTenant.FusoPadrao;
    }
}
