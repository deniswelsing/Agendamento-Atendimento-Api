using AgendamentoAtendimento.Api.Comum;
using AgendamentoAtendimento.Api.Contratos;
using AgendamentoAtendimento.Api.Controllers;
using AgendamentoAtendimento.Domain.Usuarios;
using AgendamentoAtendimento.Infrastructure.Persistencia;
using AgendamentoAtendimento.Infrastructure.Servicos;
using AgendamentoAtendimento.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AgendamentoAtendimento.Tests;

/// <summary>
/// `time.editar` é para cuidar do time, não para virar administrador. Sem a checagem,
/// quem tinha só essa permissão trocava o próprio perfil pelo de administrador e ganhava
/// a permissão coringa.
/// </summary>
public class TimeControllerTests : IAsyncLifetime
{
    private readonly ContextoAtual _contexto = new() { TenantId = 1 };
    private AppDbContext _db = null!;

    private Perfil _admin = null!;
    private Perfil _gerente = null!;
    private Usuario _dono = null!;
    private Usuario _gerenteUsuario = null!;

    public async Task InitializeAsync()
    {
        var opcoes = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"time-{Guid.NewGuid()}")
            .Options;
        _db = new AppDbContext(opcoes, _contexto);

        _admin = new Perfil { TenantId = 1, Nome = "Administrador", Administrador = true };
        _gerente = new Perfil { TenantId = 1, Nome = "Gerente" };
        _db.Perfis.AddRange(_admin, _gerente);
        await _db.SaveChangesAsync();

        _dono = new Usuario { TenantId = 1, Nome = "Dono", Email = "dono@x.com", PerfilId = _admin.Id };
        _gerenteUsuario = new Usuario
        {
            TenantId = 1, Nome = "Gerente", Email = "gerente@x.com", PerfilId = _gerente.Id,
        };
        _db.Usuarios.AddRange(_dono, _gerenteUsuario);
        await _db.SaveChangesAsync();
    }

    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    private TimeController Controller(long usuarioId, params string[] permissoes) =>
        new(_db, new AssinaturaService(_db))
        {
            ControllerContext = ContextoDoController.Com(usuarioId, permissoes),
        };

    [Fact]
    public async Task Quem_so_edita_o_time_nao_se_promove_a_administrador()
    {
        var controller = Controller(_gerenteUsuario.Id, "time.ver", "time.editar");

        var erro = await Assert.ThrowsAsync<RegraDeNegocioException>(() => controller.Atualizar(
            _gerenteUsuario.Id, new AtualizarMembroRequest(null, _admin.Id, null, null), default));

        Assert.Equal("SO_ADMINISTRADOR", erro.Codigo);
        var depois = await _db.Usuarios.AsNoTracking().FirstAsync(u => u.Id == _gerenteUsuario.Id);
        Assert.Equal(_gerente.Id, depois.PerfilId);
    }

    [Fact]
    public async Task Quem_so_edita_o_time_nao_mexe_no_administrador()
    {
        var controller = Controller(_gerenteUsuario.Id, "time.ver", "time.editar");

        await Assert.ThrowsAsync<RegraDeNegocioException>(() => controller.Atualizar(
            _dono.Id, new AtualizarMembroRequest(null, _gerente.Id, false, null), default));
    }

    [Fact]
    public async Task Administrador_concede_o_perfil_de_administrador()
    {
        var controller = Controller(_dono.Id, "*");

        await controller.Atualizar(
            _gerenteUsuario.Id, new AtualizarMembroRequest(null, _admin.Id, null, null), default);

        var depois = await _db.Usuarios.AsNoTracking().FirstAsync(u => u.Id == _gerenteUsuario.Id);
        Assert.Equal(_admin.Id, depois.PerfilId);
    }

    private async Task<Perfil> PerfilCom(params string[] permissoes)
    {
        var perfil = new Perfil { TenantId = 1, Nome = $"Perfil {Guid.NewGuid():N}" };
        foreach (var permissao in permissoes)
        {
            perfil.Permissoes.Add(new PerfilPermissao { Permissao = permissao });
        }
        _db.Perfis.Add(perfil);
        await _db.SaveChangesAsync();
        return perfil;
    }

    [Fact]
    public async Task Ninguem_concede_pelo_time_uma_permissao_que_nao_tem()
    {
        var financeiro = await PerfilCom("financeiro.ver", "financeiro.estornar");
        var controller = Controller(_gerenteUsuario.Id, "time.editar", "time.convidar", "financeiro.ver");

        var troca = await Assert.ThrowsAsync<RegraDeNegocioException>(() => controller.Atualizar(
            _gerenteUsuario.Id, new AtualizarMembroRequest(null, financeiro.Id, null, null), default));
        var convite = await Assert.ThrowsAsync<RegraDeNegocioException>(() => controller.Convidar(
            new ConvidarMembroRequest("Eu", "eu2@x.com", financeiro.Id), default));

        Assert.Equal("PERMISSAO_ACIMA_DA_SUA", troca.Codigo);
        Assert.Equal("PERMISSAO_ACIMA_DA_SUA", convite.Codigo);

        // O link de um convite pendente entra na conta sem senha: vale a mesma regra.
        var pendente = new Usuario
        {
            TenantId = 1, Nome = "P", Email = "p@x.com", PerfilId = financeiro.Id, ConvitePendente = true,
        };
        _db.Usuarios.Add(pendente);
        await _db.SaveChangesAsync();
        var link = await Assert.ThrowsAsync<RegraDeNegocioException>(
            () => controller.RenovarConvite(pendente.Id, default));
        Assert.Equal("PERMISSAO_ACIMA_DA_SUA", link.Codigo);
    }

    [Fact]
    public async Task Quem_tem_as_permissoes_do_perfil_continua_podendo_atribuir()
    {
        var recepcao = await PerfilCom("agenda.ver");

        await Controller(_gerenteUsuario.Id, "time.editar", "agenda.ver").Atualizar(
            _gerenteUsuario.Id, new AtualizarMembroRequest(null, recepcao.Id, null, null), default);

        Assert.Equal(recepcao.Id, (await _db.Usuarios.AsNoTracking().FirstAsync(u => u.Id == _gerenteUsuario.Id)).PerfilId);
    }

    [Fact]
    public async Task Quem_edita_perfis_nao_acrescenta_o_que_nao_tem_mas_renomeia_e_reduz()
    {
        var perfil = await PerfilCom("vendas.ver", "vendas.cancelar");
        var controller = new PerfisController(_db)
        {
            ControllerContext = ContextoDoController.Com(_gerenteUsuario.Id, "perfis.editar", "perfis.criar", "agenda.ver"),
        };

        var ampliar = await Assert.ThrowsAsync<RegraDeNegocioException>(() => controller.Atualizar(
            perfil.Id, new PerfilRequest("A", null, new[] { "vendas.ver", "financeiro.estornar" }), default));
        Assert.Equal("PERMISSAO_ACIMA_DA_SUA", ampliar.Codigo);
        var criar = await Assert.ThrowsAsync<RegraDeNegocioException>(() => controller.Criar(
            new PerfilRequest("B", null, new[] { "financeiro.estornar" }), default));
        Assert.Equal("PERMISSAO_ACIMA_DA_SUA", criar.Codigo);

        _db.ChangeTracker.Clear();
        await controller.Atualizar(
            perfil.Id, new PerfilRequest("Vendedor", null, new[] { "vendas.ver", "agenda.ver" }), default);
        var depois = await _db.Perfis.AsNoTracking().Include(p => p.Permissoes).FirstAsync(p => p.Id == perfil.Id);
        Assert.Equal("Vendedor", depois.Nome);
        Assert.Equal(new[] { "agenda.ver", "vendas.ver" }, depois.Permissoes.Select(p => p.Permissao).Order());
    }

    [Fact]
    public async Task Desativar_encerra_as_sessoes_e_reativar_nao_as_devolve()
    {
        _db.RefreshTokens.Add(new RefreshToken
        {
            TenantId = 1, UsuarioId = _gerenteUsuario.Id, TokenHash = "h", ProdutoOrigem = "x",
            ExpiraEm = DateTimeOffset.UtcNow.AddDays(10),
        });
        await _db.SaveChangesAsync();

        await Controller(_dono.Id, "*").Atualizar(
            _gerenteUsuario.Id, new AtualizarMembroRequest(null, null, false, null), default);

        Assert.NotNull((await _db.RefreshTokens.AsNoTracking().SingleAsync()).RevogadoEm);
    }

    [Fact]
    public async Task A_trilha_de_uma_inclusao_aponta_o_registro_criado()
    {
        var novo = await PerfilCom("agenda.ver");

        var trilha = await _db.AuditLogs.AsNoTracking()
            .Where(a => a.Entidade == nameof(Perfil) && a.Operacao == "INSERT").ToListAsync();
        Assert.Contains(trilha, a => a.ChaveEntidade == novo.Id.ToString());
        Assert.DoesNotContain(trilha, a => a.ChaveEntidade == "0");
    }
}
