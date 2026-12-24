using AgendamentoAtendimento.Api.Autenticacao;
using AgendamentoAtendimento.Api.Comum;
using AgendamentoAtendimento.Api.Contratos;
using AgendamentoAtendimento.Api.Controllers;
using AgendamentoAtendimento.Domain.Agenda;
using AgendamentoAtendimento.Domain.Assinaturas;
using AgendamentoAtendimento.Domain.Catalogo;
using AgendamentoAtendimento.Domain.Usuarios;
using AgendamentoAtendimento.Infrastructure.Persistencia.Seed;
using AgendamentoAtendimento.Infrastructure.Persistencia;
using AgendamentoAtendimento.Infrastructure.Servicos;
using AgendamentoAtendimento.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgendamentoAtendimento.Tests;

/// <summary>
/// Abrir a conta de uma empresa pelo site: ela precisa sair pronta para marcar o primeiro
/// horário, sem ninguém da plataforma no meio.
/// </summary>
public class CadastroDeEmpresaTests : IAsyncLifetime
{
    private const string Senha = "Senha@2026";
    private static readonly DateOnly Segunda = new(2030, 9, 23);
    private static readonly DateOnly Domingo = new(2030, 9, 29);

    private readonly ContextoAtual _contexto = new();
    private readonly ProtecaoDeLogin _protecao = new(0, 0);
    private AppDbContext _db = null!;

    public async Task InitializeAsync()
    {
        _db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"cadastro-{Guid.NewGuid()}").Options,
            _contexto);
        await DadosIniciais.GarantirPlanosAsync(_db);
    }

    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    private static CadastroRequest Pedido(
        string empresa = "Studio Ana", string email = "ana@studio.com", string senha = Senha, string? fuso = null) =>
        new(empresa, "Ana Souza", email, senha, fuso);

    private async Task<ActionResult<LoginResponse>> CadastrarAsync(CadastroRequest pedido)
    {
        // Cada pedido chega sem empresa e sem usuário, como numa requisição nova.
        (_contexto.TenantId, _contexto.UsuarioId, _contexto.IgnorarFiltroDeTenant) = (null, null, false);
        var opcoes = Options.Create(new OpcoesJwt { Chave = new string('k', 64) });
        var controller = new AuthController(_db, _contexto, new ServicoDeToken(opcoes), opcoes, _protecao)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        return await controller.Cadastro(pedido, new CadastroDeEmpresaService(_db, _contexto), default);
    }

    private async Task<LoginResponse> AbrirAsync(CadastroRequest pedido) =>
        Assert.IsType<LoginResponse>(Assert.IsType<OkObjectResult>((await CadastrarAsync(pedido)).Result).Value);

    private async Task<int> HorasLivresAsync(DateOnly dia, long servicoId) =>
        (await new DisponibilidadeService(_db, _contexto, RelogioDeTeste.Utc)
            .ObterDiaAsync(dia, 0, null, default, new[] { servicoId })).Livres.Count;

    [Fact]
    public async Task A_conta_nova_ja_entra_e_ja_tem_horario_para_marcar()
    {
        var login = await AbrirAsync(Pedido(email: " Ana@Studio.com "));

        Assert.NotEmpty(login.AccessToken);
        Assert.NotNull(login.RefreshToken);
        Assert.Equal(("ana@studio.com", true, true),
            (login.Usuario.Email, login.Usuario.Administrador, login.Usuario.Atendente));
        Assert.Equal(("Studio Ana", "studio-ana"), (login.Tenant.NomeEmpresa, login.Tenant.Slug));

        var assinatura = await _db.Assinaturas.Include(a => a.Plano).Include(a => a.Produtos).SingleAsync();
        Assert.True(assinatura is { LiberaAcesso: true, CobradaPeloPaddle: false, Plano.Gratuito: true });
        Assert.Equal((login.Tenant.TenantId, 1, 2),
            (assinatura.TenantId, assinatura.AssentosContratados, assinatura.Produtos.Count));
        Assert.Equal(4, await _db.Perfis.CountAsync());
        Assert.Equal(4, await _db.FormasPagamento.CountAsync());

        // O primeiro serviço cadastrado já encontra horário na segunda, e não no domingo.
        var servico = new ItemCatalogo { Nome = "Corte", Tipo = TipoItem.Servico, Preco = 60m, DuracaoMinutos = 60 };
        _db.ItensCatalogo.Add(servico);
        await _db.SaveChangesAsync();
        Assert.True(await HorasLivresAsync(Segunda, servico.Id) > 0);
        Assert.Equal(0, await HorasLivresAsync(Domingo, servico.Id));

        // Mas o domingo que ela abre só uma vez tem horário: no plano de entrada não há tela
        // onde dizer que alguém trabalha nele.
        _db.ExcecoesHorarioFuncionamento.Add(new ExcecaoHorarioFuncionamento
        {
            Data = Domingo, Fechado = false, Abertura = new TimeOnly(9, 0), Fechamento = new TimeOnly(12, 0),
        });
        await _db.SaveChangesAsync();
        Assert.True(await HorasLivresAsync(Domingo, servico.Id) > 0);
    }

    [Fact]
    public async Task No_plano_de_entrada_abrir_mais_um_dia_abre_horario_de_verdade()
    {
        await AbrirAsync(Pedido());
        var servico = new ItemCatalogo { Nome = "Corte", Tipo = TipoItem.Servico, Preco = 60m, DuracaoMinutos = 60 };
        _db.ItensCatalogo.Add(servico);
        await _db.SaveChangesAsync();

        await SalvarDiaAsync(DayOfWeek.Sunday, 9, 12);
        Assert.True(await HorasLivresAsync(Domingo, servico.Id) > 0);

        // Fechou de novo: a jornada sai junto, em vez de virar uma folga que ninguém marcou.
        await SalvarDiaAsync(DayOfWeek.Sunday, null, null);
        Assert.Equal(6, await _db.HorariosStaff.CountAsync());
    }

    [Fact]
    public async Task Jornada_que_alguem_ajustou_nao_acompanha_o_horario_da_empresa()
    {
        await AbrirAsync(Pedido());
        async Task<HorarioStaff> JornadaAsync(DayOfWeek dia) =>
            await _db.HorariosStaff.SingleAsync(j => j.DiaDaSemana == dia);

        // Num plano maior, alguém marcou folga na segunda e saída mais cedo na terça.
        (await JornadaAsync(DayOfWeek.Monday)).Trabalha = false;
        (await JornadaAsync(DayOfWeek.Tuesday)).Fim = new TimeOnly(14, 0);
        await _db.SaveChangesAsync();

        // De volta ao plano de entrada, a empresa passa a abrir mais cedo.
        await SalvarDiaAsync(DayOfWeek.Monday, 7, 18);
        await SalvarDiaAsync(DayOfWeek.Tuesday, 7, 18);
        await SalvarDiaAsync(DayOfWeek.Wednesday, 7, 18);

        Assert.False((await JornadaAsync(DayOfWeek.Monday)).Trabalha);
        Assert.Equal(new TimeOnly(8, 0), (await JornadaAsync(DayOfWeek.Tuesday)).Inicio);
        Assert.Equal(new TimeOnly(7, 0), (await JornadaAsync(DayOfWeek.Wednesday)).Inicio);

        // E no plano com jornada por pessoa, nem quem estava igual acompanha.
        (await _db.Assinaturas.SingleAsync()).PlanoId = (await _db.Planos.SingleAsync(p => p.Codigo == "PLATINUM")).Id;
        await _db.SaveChangesAsync();
        await SalvarDiaAsync(DayOfWeek.Wednesday, 9, 18);
        Assert.Equal(new TimeOnly(7, 0), (await JornadaAsync(DayOfWeek.Wednesday)).Inicio);
    }

    private Task SalvarDiaAsync(DayOfWeek dia, int? abre, int? fecha) =>
        new HorariosController(_db, RelogioDeTeste.Utc, new AssinaturaService(_db))
        {
            ControllerContext = ContextoDoController.Com("*"),
        }.SalvarFuncionamento(new[]
        {
            new HorarioFuncionamentoRequest(
                dia, abre is not null, abre is { } a ? new TimeOnly(a, 0) : null,
                fecha is { } f ? new TimeOnly(f, 0) : null, null, null),
        }, default);

    [Theory]
    [InlineData("Studio Ana", "studio-ana", "studio-ana-2")]
    [InlineData("Café & Cia.", "cafe-cia", "cafe-cia-2")]
    [InlineData("!!!", "empresa", "empresa-2")]
    [InlineData("X", "empresa-x", "empresa-x-2")]
    public async Task Empresas_de_mesmo_nome_ganham_enderecos_diferentes(string nome, string um, string dois)
    {
        Assert.Equal(um, (await AbrirAsync(Pedido(nome, "a@x.com"))).Tenant.Slug);
        Assert.Equal(dois, (await AbrirAsync(Pedido(nome, "b@x.com"))).Tenant.Slug);
    }

    [Fact]
    public async Task O_endereco_nao_e_o_da_pagina_publica_de_outra_empresa_e_cabe_na_coluna()
    {
        var outra = await AbrirAsync(Pedido("Outra", "outra@x.com"));
        _db.PaginasPublicas.Add(new ConfiguracaoPaginaPublica { TenantId = outra.Tenant.TenantId, Slug = "studio-ana" });
        await _db.SaveChangesAsync();

        Assert.Equal("studio-ana-2", (await AbrirAsync(Pedido())).Tenant.Slug);
        Assert.InRange((await AbrirAsync(Pedido(new string('a', 200), "c@x.com"))).Tenant.Slug.Length, 3, 60);
    }

    [Theory]
    [InlineData("America/Manaus", "America/Manaus")]
    [InlineData("Europe/Lisbon", "Europe/Lisbon")]
    [InlineData(null, "America/Sao_Paulo")]
    [InlineData("UTC", "America/Sao_Paulo")] // navegador que esconde onde está
    [InlineData("Etc/GMT+3", "America/Sao_Paulo")]
    [InlineData("Marte/Base", "America/Sao_Paulo")]
    public async Task O_fuso_e_o_do_aparelho_quando_ele_diz_um_lugar(string? informado, string gravado) =>
        Assert.Equal(gravado, (await AbrirAsync(Pedido(fuso: informado))).Tenant.FusoHorario);

    [Fact]
    public async Task Quem_ja_tem_conta_e_avisado_so_se_souber_a_senha()
    {
        await AbrirAsync(Pedido());

        var repetida = Assert.IsType<ConflictObjectResult>((await CadastrarAsync(Pedido("Outra"))).Result);
        Assert.Equal("JA_TEM_CONTA", Assert.IsType<ErroApi>(repetida.Value).Code);

        // Com outra senha a Api não conta que o e-mail existe: abre outra empresa.
        Assert.Equal("Outra", (await AbrirAsync(Pedido("Outra", senha: "OutraSenha1"))).Tenant.NomeEmpresa);
        Assert.Equal(2, await _db.Tenants.CountAsync());
    }

    [Fact]
    public async Task O_mesmo_pedido_duas_vezes_ao_mesmo_tempo_nao_abre_duas_empresas()
    {
        await AbrirAsync(Pedido());

        // O segundo conferiu a senha quando a primeira conta ainda não existia.
        var segunda = await new CadastroDeEmpresaService(_db, _contexto).AbrirAsync(
            new NovaEmpresa("Studio Ana", "Ana Souza", "ana@studio.com", "hash", JaConferidas: Array.Empty<long>()));

        Assert.Null(segunda);
        Assert.Equal(1, await _db.Tenants.CountAsync());
    }

    [Fact]
    public async Task Um_email_nao_abre_contas_sem_fim()
    {
        // Entrar confere a senha em todas as contas do e-mail, e cada conferência é cara.
        var dono = (await AbrirAsync(Pedido())).Usuario;
        var perfil = await _db.Perfis.FirstAsync();
        var outras = Enumerable.Range(2, CadastroDeEmpresaService.MaximoPorEmail - 1).Select(i => new Usuario
        {
            TenantId = i * 100, Nome = "Ana", Email = dono.Email, PerfilId = perfil.Id,
        }).ToList();
        _db.Usuarios.AddRange(outras);
        await _db.SaveChangesAsync();

        // Convite que ainda não foi aceito não tem senha para conferir, e não conta.
        await AbrirAsync(Pedido("Mais uma", senha: "OutraSenha1"));
        outras.ForEach(u => u.SenhaHash = "x");
        await _db.SaveChangesAsync();

        var recusa = await Assert.ThrowsAsync<RegraDeNegocioException>(
            () => CadastrarAsync(Pedido("E outra", senha: "OutraSenha2")));

        Assert.Equal("CONTAS_DEMAIS", recusa.Codigo);
        Assert.Equal("Outra", (await AbrirAsync(Pedido("Outra", "bia@x.com"))).Tenant.NomeEmpresa);
    }

    [Theory]
    [InlineData(" ", "ana@x.com", Senha)]
    [InlineData("Studio", "ana@x", Senha)]
    [InlineData("Studio", null, Senha)]
    [InlineData("Studio", "ana@x.com", "1234567")]
    [InlineData("Studio", "ana@x.com", null)]
    public async Task Dado_que_falta_ou_nao_presta_nao_abre_conta(string empresa, string? email, string? senha)
    {
        try
        {
            Assert.IsType<BadRequestObjectResult>((await CadastrarAsync(Pedido(empresa, email!, senha!))).Result);
        }
        catch (RegraDeNegocioException)
        {
            // A outra forma de a Api responder 400.
        }

        Assert.Empty(await _db.Tenants.ToListAsync());
    }
}
