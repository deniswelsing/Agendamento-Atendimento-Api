using System.Text.Json;
using AgendamentoAtendimento.Api.Autenticacao;
using AgendamentoAtendimento.Api.Comum;
using AgendamentoAtendimento.Api.Contratos;
using AgendamentoAtendimento.Api.Controllers;
using AgendamentoAtendimento.Domain.Assinaturas;
using AgendamentoAtendimento.Domain.MultiTenancy;
using AgendamentoAtendimento.Domain.Usuarios;
using AgendamentoAtendimento.Infrastructure.Persistencia;
using AgendamentoAtendimento.Infrastructure.Servicos;
using AgendamentoAtendimento.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static AgendamentoAtendimento.Tests.PaddleDeTeste;

namespace AgendamentoAtendimento.Tests;

/// <summary>
/// A venda pelo Paddle: a compra que a Api abre, os avisos que a aplicam e a troca de plano. O
/// que está em jogo é dinheiro, então cada teste diz quem pagaria a mais, ou usaria sem pagar.
/// </summary>
public class PaddleTests : IAsyncLifetime
{
    private const long Basic = 1;
    private const long Platinum = 2;
    private const long Ultimate = 3;

    private readonly ContextoAtual _contexto = new() { TenantId = 1, UsuarioId = 1 };
    private readonly PaddleDeTeste _paddle = new();
    private readonly CacheDeAssinatura _cache = new();
    private AppDbContext _db = null!;
    private long _perfilId;

    public async Task InitializeAsync()
    {
        _db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"paddle-{Guid.NewGuid()}").Options,
            _contexto);

        _db.Tenants.Add(new Tenant { Id = 1, Slug = "um", NomeEmpresa = "Um" });
        _db.Planos.AddRange(
            new Plano
            {
                Id = Basic, Codigo = "BASIC", Nome = "Basic", Ordem = 1, UsuariosIncluidos = 1, LimiteUsuarios = 1,
                PrecoMensalUsd = 0m, PrecoAnualUsd = 0m,
            },
            new Plano
            {
                Id = Platinum, Codigo = "PLATINUM", Nome = "Platinum", Ordem = 2, UsuariosIncluidos = 5,
                LimiteUsuarios = 25, PrecoMensalUsd = 99m, PrecoAnualUsd = 948m,
            },
            new Plano
            {
                Id = Ultimate, Codigo = "ULTIMATE", Nome = "Ultimate", Ordem = 3, UsuariosIncluidos = 15,
                PrecoMensalUsd = 199m, PrecoAnualUsd = 1908m, PaddlePriceIdAnual = "pri_ultimate_anual",
            });
        _db.Assinaturas.Add(new Assinatura
        {
            TenantId = 1, PlanoId = Basic, Gateway = GatewayPagamento.Manual, Status = StatusAssinatura.Ativa,
        });
        var perfil = new Perfil { TenantId = 1, Nome = "Administrador", Administrador = true };
        _db.Perfis.Add(perfil);
        await _db.SaveChangesAsync();
        _perfilId = perfil.Id;
        await EquipeAsync(1);
    }

    public Task DisposeAsync() => _db.DisposeAsync().AsTask();

    private async Task EquipeAsync(int pessoas)
    {
        for (var i = await _db.Usuarios.CountAsync(); i < pessoas; i++)
        {
            _db.Usuarios.Add(new Usuario { Nome = $"U{i}", Email = $"u{i}@um.com", PerfilId = _perfilId });
        }
        await _db.SaveChangesAsync();
    }

    private AssinaturaController Controller(IDictionary<string, string?>? config = null) =>
        _paddle.Controller(_db, _contexto, _cache, config ?? Chaves());

    private Task<Assinatura> AtualAsync() =>
        _db.Assinaturas.AsNoTracking().Include(a => a.Plano).FirstAsync(a => a.TenantId == 1);

    /// <summary>A Api abriu esta compra para esta empresa.</summary>
    private async Task AbertaAsync(string compra, long tenantId = 1)
    {
        if (await _db.EventosGateway.AnyAsync(e => e.EventoExternoId == compra))
        {
            return;
        }

        _db.EventosGateway.Add(new EventoGateway
        {
            Gateway = GatewayPagamento.Paddle, EventoExternoId = compra, Tipo = "compra.aberta", TenantId = tenantId,
            Payload = "{}",
        });
        await _db.SaveChangesAsync();
    }

    /// <summary>Os avisos que chegaram, sem as compras abertas, que ficam na mesma tabela.</summary>
    private Task<List<EventoGateway>> AvisosAsync() =>
        _db.EventosGateway.AsNoTracking().Where(e => e.Tipo != "compra.aberta").ToListAsync();

    private Task AvisarAsync(string evento, string tipo, string dados) =>
        _paddle.EntregarAsync(_db, _contexto, Aviso(evento, tipo, dados), cache: _cache);

    private Task<string> ComprarAsync(string assinatura = "sub_1", int minuto = 1) =>
        ComprarAsync(assinatura, minuto, (PlatinumMensal, 1));

    /// <summary>A Api abre a compra, a pessoa paga, e o Paddle avisa que a assinatura nasceu.</summary>
    private async Task<string> ComprarAsync(string assinatura, int minuto, params (string, int)[] itens)
    {
        await AbertaAsync($"txn_{assinatura}");
        _paddle.Assinaturas[assinatura] = Assinatura(assinatura, "active", minuto, itens);
        await NasceuAsync(assinatura);
        return assinatura;
    }

    private Task NasceuAsync(string assinatura) =>
        AvisarAsync($"evt_{assinatura}", EventoPaddle.Nascimento,
            Nascida(_paddle.Assinaturas[assinatura], $"txn_{assinatura}"));

    private static async Task<string> RecusaAsync(Func<Task> acao) =>
        (await Assert.ThrowsAsync<RegraDeNegocioException>(acao)).Codigo!;

    private static T Corpo<T>(ActionResult<T> resposta) =>
        Assert.IsAssignableFrom<T>(Assert.IsAssignableFrom<ObjectResult>(resposta.Result).Value);

    // ------------------------------------------------------------------------- comprar

    private static string Transacao(
        string total, string moeda = "USD", string semImposto = "0", string id = "txn_1") =>
        Resposta("{\"id\":\"" + id + "\",\"checkout\":{\"url\":\"https://painel.exemplo.com/pagamento?_ptxn=" + id + "\"},"
            + "\"details\":{\"totals\":{\"subtotal\":\"" + semImposto + "\",\"total\":\"" + total
            + "\",\"currency_code\":\"" + moeda + "\"}}}");

    [Fact]
    public async Task A_compra_sai_com_os_itens_do_plano_e_sem_dado_de_ninguem()
    {
        _paddle.Responder(Transacao("11900"));

        var checkout = Corpo(await Controller().CheckoutPaddle(
            new PaddleCheckoutRequest(Platinum, CicloCobranca.Mensal, 7, ""), default));

        Assert.Equal("https://painel.exemplo.com/pagamento?_ptxn=txn_1", checkout.CheckoutUrl);
        var (rota, corpo) = Assert.Single(_paddle.Pedidos);
        Assert.Equal("POST transactions", rota);
        // Cinco vêm no plano; as outras duas são cobradas à parte.
        Assert.Contains($"{{\"price_id\":\"{PlatinumMensal}\",\"quantity\":1}}", corpo);
        Assert.Contains($"{{\"price_id\":\"{PessoaMensal}\",\"quantity\":2}}", corpo);
        Assert.Contains("https://painel.exemplo.com/pagamento", corpo);
        Assert.Contains("\"currency_code\":\"USD\"", corpo);
        Assert.DoesNotContain("@um.com", corpo);
        // Abrir a compra não libera nada, mas deixa anotado de quem ela é.
        Assert.Equal(Basic, (await AtualAsync()).PlanoId);
        var registro = await _db.EventosGateway.SingleAsync();
        Assert.Equal(("txn_1", "compra.aberta", 1L), (registro.EventoExternoId, registro.Tipo, registro.TenantId));
    }

    [Theory]
    [InlineData("9900", "USD", "0", true)]
    [InlineData("10800", "USD", "9900", true)] // imposto somado por fora
    [InlineData("94800", "USD", "94800", false)] // o preço anual no lugar do mensal
    [InlineData("9900", "BRL", "9900", false)]
    public async Task Preco_diferente_do_anunciado_nao_chega_a_quem_compra(
        string total, string moeda, string semImposto, bool passa)
    {
        _paddle.Responder(Transacao(total, moeda, semImposto));
        var compra = () => Controller().CheckoutPaddle(
            new PaddleCheckoutRequest(Platinum, CicloCobranca.Mensal, 1, ""), default);

        if (passa)
        {
            Assert.NotEmpty(Corpo(await compra()).CheckoutUrl);
        }
        else
        {
            Assert.Equal("PRECO_DIVERGENTE", await RecusaAsync(compra));
        }
    }

    [Fact]
    public async Task O_que_nao_da_para_vender_e_recusado_antes_de_falar_com_o_Paddle()
    {
        Task Comprar(long plano, CicloCobranca ciclo, int pessoas, IDictionary<string, string?>? config = null) =>
            Controller(config).CheckoutPaddle(new PaddleCheckoutRequest(plano, ciclo, pessoas, ""), default);

        // Sem o segredo do webhook a compra seria paga e nunca aplicada.
        var semSegredo = Chaves();
        semSegredo["Paddle:WebhookSecret"] = "";
        Assert.Equal("PADDLE_NAO_CONFIGURADO",
            await RecusaAsync(() => Comprar(Platinum, CicloCobranca.Mensal, 1, semSegredo)));

        // O id que o seed grava é só a marca de onde o número entra.
        Assert.Equal("PLANO_SEM_PADDLE", await RecusaAsync(() => Comprar(Ultimate, CicloCobranca.Anual, 1)));
        Assert.Equal("PLANO_SEM_PADDLE", await RecusaAsync(() => Comprar(Basic, CicloCobranca.Mensal, 1)));
        Assert.Equal("ACIMA_DO_LIMITE", await RecusaAsync(() => Comprar(Platinum, CicloCobranca.Mensal, 26)));

        var semPessoa = Chaves();
        semPessoa.Remove("Paddle:Precos:PESSOA_ADICIONAL:Mensal");
        Assert.Equal("PESSOA_SEM_PADDLE",
            await RecusaAsync(() => Comprar(Platinum, CicloCobranca.Mensal, 6, semPessoa)));

        Assert.Empty(_paddle.Pedidos);
    }

    [Fact]
    public async Task Com_uma_assinatura_em_pe_nao_abre_outra_que_cobraria_em_dobro()
    {
        await ComprarAsync();
        var outra = () => Controller().CheckoutPaddle(
            new PaddleCheckoutRequest(Ultimate, CicloCobranca.Mensal, 15, ""), default);

        Assert.Equal("JA_ASSINA", await RecusaAsync(outra));

        await AvisarAsync("evt_2", "subscription.past_due",
            Assinatura("sub_1", "past_due", 2, (PlatinumMensal, 1)));
        Assert.Equal("PAGAMENTO_ATRASADO", await RecusaAsync(outra));
        Assert.Empty(_paddle.Pedidos);
    }

    private static string Situacao(string compra, string status, string? assinatura = null) =>
        Resposta(JsonSerializer.Serialize(new { id = compra, status, subscription_id = assinatura }));

    private Task<PaddleCheckoutDto> AbrirPlatinumAsync() => CheckoutAsync(Platinum, "9900", "txn_1");

    private async Task<PaddleCheckoutDto> CheckoutAsync(long plano, string total, string compra)
    {
        _paddle.Responder(Transacao(total, id: compra));
        return Corpo(await Controller().CheckoutPaddle(
            new PaddleCheckoutRequest(plano, CicloCobranca.Mensal, 1, ""), default));
    }

    [Fact]
    public async Task Abrir_outra_compra_faz_a_anterior_deixar_de_cobrar()
    {
        await AbrirPlatinumAsync();
        // Outra aba, outro plano. As duas páginas de pagar ficariam abertas ao mesmo tempo.
        _paddle.Responder(Situacao("txn_1", "ready")).Responder(Situacao("txn_1", "canceled"));
        await CheckoutAsync(Ultimate, "19900", "txn_2");

        Assert.Equal(
            new[] { "POST transactions", "GET transactions/txn_1", "PATCH transactions/txn_1", "POST transactions" },
            _paddle.Pedidos.Select(p => p.Rota));
        Assert.Equal("{\"status\":\"canceled\"}", _paddle.Pedidos[2].Corpo);

        // A que já deu lugar a outra não é mais consultada. A que o Paddle não mostra (a chave
        // passou a ser de outra conta) também não prende a empresa.
        _paddle.Recusar("not_found");
        await CheckoutAsync(Platinum, "9900", "txn_3");
        Assert.Equal("GET transactions/txn_2", _paddle.Pedidos[4].Rota);
        Assert.Equal("txn_3", (await _db.EventosGateway.SingleAsync(e => !e.Processado)).EventoExternoId);
    }

    [Theory]
    [InlineData("paid")]
    [InlineData("completed")]
    public async Task Com_um_pagamento_que_acabou_de_entrar_nao_se_abre_outro(string situacao)
    {
        await AbrirPlatinumAsync();
        // Pago numa aba, e o aviso ainda não chegou: aqui a empresa continua no plano gratuito.
        _paddle.Responder(Situacao("txn_1", situacao));

        Assert.Equal("PAGAMENTO_ENTRANDO", await RecusaAsync(() => Controller().CheckoutPaddle(
            new PaddleCheckoutRequest(Ultimate, CicloCobranca.Mensal, 1, ""), default)));
        Assert.Equal(2, _paddle.Pedidos.Count);
    }

    /// <summary>
    /// Paga antes de as compras serem fechadas pelo aviso, ou com o aviso perdido: a linha ficou
    /// em aberto para sempre, e não pode travar todas as compras seguintes.
    /// </summary>
    [Theory]
    [InlineData("sub_1", null)]
    [InlineData("sub_9", "canceled")]
    [InlineData("sub_9", "active")]
    [InlineData(null, null)]
    public async Task Compra_paga_so_trava_a_nova_enquanto_ainda_pode_virar_um_plano(
        string? assinatura, string? noPaddle)
    {
        await ComprarAsync();
        await AvisarAsync("evt_2", "subscription.canceled", Assinatura("sub_1", "canceled", 2));
        var antiga = await _db.EventosGateway.SingleAsync(e => e.Tipo == "compra.aberta");
        antiga.Processado = false;
        await _db.SaveChangesAsync();
        if (noPaddle is not null)
        {
            _paddle.Assinaturas[assinatura!] = Assinatura(assinatura!, noPaddle, 3);
        }

        _paddle.Responder(Situacao(antiga.EventoExternoId, "completed", assinatura));
        if (assinatura is null || noPaddle == "active")
        {
            Assert.Equal("PAGAMENTO_ENTRANDO", await RecusaAsync(() => Controller().CheckoutPaddle(
                new PaddleCheckoutRequest(Ultimate, CicloCobranca.Mensal, 1, ""), default)));
            Assert.False(antiga.Processado);
            return;
        }

        await CheckoutAsync(Ultimate, "19900", "txn_2");
        Assert.Equal("txn_2", (await _db.EventosGateway.SingleAsync(e => !e.Processado)).EventoExternoId);
    }

    /// <summary>Sem saber da anterior, abrir outra deixaria dois links cobrando.</summary>
    [Theory]
    [InlineData("internal_error")]
    [InlineData("forbidden")]
    [InlineData("too_many_requests")]
    public async Task Sem_saber_da_compra_anterior_nao_se_abre_outra(string erro)
    {
        await AbrirPlatinumAsync();
        _paddle.Recusar(erro);

        Assert.Equal("PADDLE_RECUSOU", await RecusaAsync(() => Controller().CheckoutPaddle(
            new PaddleCheckoutRequest(Ultimate, CicloCobranca.Mensal, 1, ""), default)));
        Assert.Equal("GET transactions/txn_1", _paddle.Pedidos[^1].Rota);
        Assert.Equal("txn_1", (await _db.EventosGateway.SingleAsync(e => !e.Processado)).EventoExternoId);
    }

    [Fact]
    public async Task Quem_cancelou_assina_de_novo_sem_esbarrar_na_compra_antiga()
    {
        await ComprarAsync();
        await AvisarAsync("evt_2", "subscription.canceled", Assinatura("sub_1", "canceled", 2));

        await CheckoutAsync(Ultimate, "19900", "txn_2");

        // A primeira compra está paga há tempos: perguntar por ela diria que há um pagamento entrando.
        Assert.Equal("POST transactions", Assert.Single(_paddle.Pedidos).Rota);
    }

    [Fact]
    public async Task Recusa_e_queda_do_Paddle_viram_mensagem_que_a_pessoa_entende()
    {
        var comprar = () => Controller().CheckoutPaddle(
            new PaddleCheckoutRequest(Platinum, CicloCobranca.Mensal, 1, ""), default);

        _paddle.Recusar("transaction_checkout_url_domain_is_not_approved");
        Assert.Equal("PADDLE_RECUSOU", await RecusaAsync(comprar));
        _paddle.Cair();
        Assert.Equal("PADDLE_FORA_DO_AR", await RecusaAsync(comprar));
        _paddle.Responder("<html>502</html>", System.Net.HttpStatusCode.BadGateway);
        Assert.Equal("PADDLE_FORA_DO_AR", await RecusaAsync(comprar));
    }

    [Fact]
    public void A_pagina_de_pagamento_recebe_so_o_que_e_publico()
    {
        var pagina = Corpo(Controller().PaginaDePagamento());

        Assert.Equal(new PaginaDePagamentoDto("test_token", "sandbox"), pagina);
        Assert.Throws<RegraDeNegocioException>(() => Controller(new Dictionary<string, string?>()).PaginaDePagamento());
    }

    // -------------------------------------------------------------------------- avisos

    [Fact]
    public async Task Aviso_sem_assinatura_valida_e_recusado()
    {
        await AbertaAsync("txn_1");
        var corpo = Aviso("evt_1", EventoPaddle.Nascimento,
            Nascida(Assinatura("sub_1", "active", 1, (PlatinumMensal, 1)), "txn_1"));

        foreach (var cabecalho in new[]
        {
            "", "ts=99999999999999999999;h1=ab",
            WebhookPaddle.Assinar(corpo, "outro-segredo", DateTimeOffset.UtcNow),
            // Assinado certo, mas velho: é replay.
            WebhookPaddle.Assinar(corpo, Segredo, DateTimeOffset.UtcNow.AddHours(-1)),
        })
        {
            Assert.IsType<UnauthorizedObjectResult>(await _paddle.EntregarAsync(_db, _contexto, corpo, cabecalho));
        }

        Assert.Equal(Basic, (await AtualAsync()).PlanoId);
        Assert.Empty(await AvisosAsync());
    }

    [Theory]
    [InlineData("-9223372036854775808")]
    [InlineData("9223372036854775807")]
    public void Horario_absurdo_no_cabecalho_e_so_uma_assinatura_invalida(string ts) =>
        Assert.False(WebhookPaddle.AssinaturaValida($"ts={ts};h1=ab", "{}", Segredo, DateTimeOffset.UtcNow));

    [Fact]
    public async Task A_compra_paga_libera_o_plano_uma_vez_so()
    {
        await AbertaAsync("txn_1");
        _paddle.Assinaturas["sub_1"] = Assinatura("sub_1", "active", 1, (PlatinumAnual, 1), (PessoaAnual, 2));
        var corpo = Aviso("evt_1", EventoPaddle.Nascimento, Nascida(_paddle.Assinaturas["sub_1"], "txn_1"));

        Assert.IsType<OkResult>(await _paddle.EntregarAsync(_db, _contexto, corpo));

        var atual = await AtualAsync();
        Assert.Equal((Platinum, CicloCobranca.Anual, 7), (atual.PlanoId, atual.Ciclo, atual.AssentosContratados));
        Assert.True(atual.CobradaPeloPaddle);
        Assert.Equal(("sub_1", "ctm_1"), (atual.PaddleSubscriptionId, atual.PaddleCustomerId));
        Assert.Equal(new DateTimeOffset(2027, 1, 24, 12, 0, 0, TimeSpan.Zero), atual.ProximaCobranca);
        Assert.True(Assert.Single(await AvisosAsync()).Processado);

        // Reentregue: responde 200 e não reaplica.
        (await _db.Assinaturas.FirstAsync()).AssentosContratados = 9;
        await _db.SaveChangesAsync();
        Assert.IsType<OkResult>(await _paddle.EntregarAsync(_db, _contexto, corpo));
        Assert.Equal(9, (await AtualAsync()).AssentosContratados);
    }

    [Fact]
    public async Task Compra_que_a_Api_nao_abriu_nao_vale_para_empresa_nenhuma()
    {
        // O token do checkout é público: dá para pagar uma compra e escrever nela qualquer empresa.
        var montada = Assinatura("sub_x", "active", 1, (UltimateMensal, 1))
            .Replace("\"status\":", "\"custom_data\":{\"tenant_id\":\"1\"},\"status\":");
        await AvisarAsync("evt_1", EventoPaddle.Nascimento, Nascida(montada, "txn_de_fora"));

        // Nem a de outra empresa vale para esta.
        await AbertaAsync("txn_da_outra", tenantId: 2);
        _paddle.Assinaturas["sub_y"] = Assinatura("sub_y", "active", 1, (UltimateMensal, 1));
        await AvisarAsync("evt_2", EventoPaddle.Nascimento, Nascida(_paddle.Assinaturas["sub_y"], "txn_da_outra"));

        // E o número de um aviso não passa por uma compra aberta.
        await AvisarAsync("evt_3", EventoPaddle.Nascimento, Nascida(montada, "evt_1"));

        Assert.Equal(Basic, (await AtualAsync()).PlanoId);
        Assert.All(await AvisosAsync(), e => Assert.False(e.Processado));
    }

    [Fact]
    public async Task Assinatura_que_ja_foi_cancelada_quando_o_aviso_chega_nao_libera_nada()
    {
        // O aviso falhou, a pessoa cancelou nesse meio tempo, e o Paddle entregou o antigo de novo.
        await AbertaAsync("txn_sub_1");
        _paddle.Assinaturas["sub_1"] = Assinatura("sub_1", "canceled", 5, (PlatinumMensal, 1));

        await AvisarAsync("evt_1", EventoPaddle.Nascimento,
            Nascida(Assinatura("sub_1", "active", 1, (PlatinumMensal, 1)), "txn_sub_1"));

        Assert.Equal(Basic, (await AtualAsync()).PlanoId);
    }

    [Fact]
    public async Task Sem_resposta_do_Paddle_vale_o_que_o_aviso_disse()
    {
        await AbertaAsync("txn_sub_1");
        _paddle.Cair();

        await AvisarAsync("evt_1", EventoPaddle.Nascimento,
            Nascida(Assinatura("sub_1", "active", 1, (PlatinumMensal, 1)), "txn_sub_1"));

        Assert.Equal(Platinum, (await AtualAsync()).PlanoId);
    }

    [Fact]
    public async Task O_plano_sai_dos_itens_pagos()
    {
        // A compra foi aberta aqui, e no navegador alguém trocou o que estava nela. Dez dólares
        // de uma pessoa a mais não compram plano nenhum, nem o preço de outro produto da mesma
        // conta do Paddle, nem mais gente do que o plano aceita.
        await ComprarAsync("sub_x", 1, (PessoaMensal, 1));
        await ComprarAsync("sub_y", 1, (Preco("outroproduto"), 1));
        await ComprarAsync("sub_z", 1, (PlatinumMensal, 1), (PessoaMensal, 21));

        Assert.Equal((Basic, GatewayPagamento.Manual), ((await AtualAsync()).PlanoId, (await AtualAsync()).Gateway));
        Assert.All(await AvisosAsync(), e => Assert.NotNull(e.Erro));
    }

    [Fact]
    public async Task Aviso_que_chega_atrasado_nao_desfaz_o_mais_novo()
    {
        await ComprarAsync();
        await AvisarAsync("evt_3", "subscription.updated",
            Assinatura("sub_1", "active", 3, (UltimateMensal, 1)));

        await AvisarAsync("evt_2", "subscription.updated",
            Assinatura("sub_1", "active", 2, (PlatinumMensal, 1)));

        Assert.Equal(Ultimate, (await AtualAsync()).PlanoId);
    }

    [Theory]
    [InlineData("platinumantigo", "pessoamensal")]
    [InlineData("platinummensal", "pessoaantiga")]
    public async Task Preco_que_saiu_da_tabela_nao_tira_nada_de_quem_ja_paga(string plano, string pessoa)
    {
        await ComprarAsync("sub_1", 1, (PlatinumMensal, 1), (PessoaMensal, 1));

        // A tabela subiu depois da compra: a renovação vem com o id antigo.
        await AvisarAsync("evt_2", "subscription.updated",
            Assinatura("sub_1", "active", 2, (Preco(plano), 1), (Preco(pessoa), 1)));

        var atual = await AtualAsync();
        Assert.Equal((Platinum, 6, StatusAssinatura.Ativa), (atual.PlanoId, atual.AssentosContratados, atual.Status));
        Assert.Equal(DateTimeOffset.Parse(Hora(2)), atual.EstadoDoGatewayEm);
    }

    [Fact]
    public async Task Cancelar_encerra_e_um_aviso_atrasado_nao_ressuscita()
    {
        await ComprarAsync();
        await AvisarAsync("evt_2", "subscription.canceled", Assinatura("sub_1", "canceled", 5));
        Assert.Equal(StatusAssinatura.Cancelada, (await AtualAsync()).Status);

        await AvisarAsync("evt_3", "subscription.updated",
            Assinatura("sub_1", "active", 6, (PlatinumMensal, 1)));
        Assert.Equal(StatusAssinatura.Cancelada, (await AtualAsync()).Status);

        // Contratar de novo é outra assinatura, e essa vale. A antiga já não existe no Paddle:
        // não há o que cancelar lá.
        await ComprarAsync("sub_2", 7);
        Assert.Equal((StatusAssinatura.Ativa, "sub_2"),
            ((await AtualAsync()).Status, (await AtualAsync()).PaddleSubscriptionId));
        Assert.Empty(_paddle.Pedidos);
    }

    [Fact]
    public async Task Cancelar_uma_assinatura_antiga_nao_derruba_a_atual()
    {
        await ComprarAsync();

        await AvisarAsync("evt_2", "subscription.canceled", Assinatura("sub_0", "canceled", 5));

        Assert.Equal(StatusAssinatura.Ativa, (await AtualAsync()).Status);
    }

    [Fact]
    public async Task Pausar_suspende_e_voltar_reativa()
    {
        await ComprarAsync();
        await AvisarAsync("evt_2", "subscription.paused",
            Assinatura("sub_1", "paused", 2, (PlatinumMensal, 1)));
        Assert.Equal(StatusAssinatura.Suspensa, (await AtualAsync()).Status);

        await AvisarAsync("evt_3", "subscription.resumed",
            Assinatura("sub_1", "active", 3, (PlatinumMensal, 1)));
        Assert.Equal((StatusAssinatura.Ativa, Platinum), ((await AtualAsync()).Status, (await AtualAsync()).PlanoId));
    }

    [Fact]
    public async Task Pagamento_em_atraso_da_sete_dias_que_nao_recomecam()
    {
        await ComprarAsync();
        await AvisarAsync("evt_2", "subscription.past_due",
            Assinatura("sub_1", "past_due", 2, (PlatinumMensal, 1)));
        // Cada tentativa de cobrar avisa de novo.
        await AvisarAsync("evt_3", "subscription.updated",
            Assinatura("sub_1", "past_due", 30, (PlatinumMensal, 1)));

        var atual = await AtualAsync();
        Assert.Equal(StatusAssinatura.EmPeriodoDeGraca, atual.Status);
        Assert.Equal(DateTimeOffset.Parse(Hora(2)).AddDays(7), atual.FimPeriodoDeGraca);

        await AvisarAsync("evt_4", "subscription.updated",
            Assinatura("sub_1", "active", 40, (PlatinumMensal, 1)));
        Assert.Equal((StatusAssinatura.Ativa, null), ((await AtualAsync()).Status, (await AtualAsync()).FimPeriodoDeGraca));
    }

    [Theory]
    [InlineData(1, 2)] // a mais nova chega por último
    [InlineData(2, 1)] // a mais velha chega por último
    public async Task Duas_compras_juntas_ficam_com_a_mais_nova_e_a_outra_e_cancelada(int primeira, int segunda)
    {
        _paddle.Responder(Resposta("{}"));
        await ComprarAsync($"sub_{primeira}", primeira);
        await ComprarAsync($"sub_{segunda}", segunda);
        // O segundo aviso da que saiu não a traz de volta nem a cancela outra vez.
        await AvisarAsync("evt_3", "subscription.activated",
            Assinatura("sub_1", "active", 1, (PlatinumMensal, 1)));

        Assert.Equal("sub_2", (await AtualAsync()).PaddleSubscriptionId);
        Assert.Equal("POST subscriptions/sub_1/cancel", Assert.Single(_paddle.Pedidos).Rota);
    }

    [Fact]
    public async Task Compra_paga_vale_mais_que_uma_pausada_mexida_depois_dela()
    {
        await ComprarAsync("sub_1", 1);
        await AvisarAsync("evt_2", "subscription.paused", Assinatura("sub_1", "paused", 30));
        _paddle.Responder(Resposta("{}"));

        // Paga antes da última mudança da pausada, e o aviso chegou depois.
        await ComprarAsync("sub_2", 20);

        Assert.Equal((StatusAssinatura.Ativa, "sub_2"),
            ((await AtualAsync()).Status, (await AtualAsync()).PaddleSubscriptionId));
        Assert.Equal("POST subscriptions/sub_1/cancel", Assert.Single(_paddle.Pedidos).Rota);
    }

    [Fact]
    public async Task A_que_sobrou_e_cancelada_na_proxima_entrega_quando_a_primeira_falha()
    {
        await ComprarAsync("sub_1", 1);
        _paddle.Cair();
        // Sem o 200, o Paddle entrega de novo. A compra nova já vale.
        await Assert.ThrowsAsync<RegraDeNegocioException>(() => ComprarAsync("sub_2", 2));
        _contexto.TenantId = 1;
        Assert.Equal("sub_2", (await AtualAsync()).PaddleSubscriptionId);

        _paddle.Responder(Resposta("{}"));
        await NasceuAsync("sub_2");
        await NasceuAsync("sub_2");

        Assert.Equal(
            new[] { "POST subscriptions/sub_1/cancel", "POST subscriptions/sub_1/cancel" },
            _paddle.Pedidos.Select(p => p.Rota));
    }

    [Fact]
    public async Task A_que_sobrou_e_ja_estava_cancelada_nao_e_falha()
    {
        await ComprarAsync("sub_1", 1);
        _paddle.Assinaturas["sub_1"] = Assinatura("sub_1", "canceled", 2);
        _paddle.Recusar("subscription_update_when_canceled");

        await ComprarAsync("sub_2", 3);

        Assert.All(await AvisosAsync(), e => Assert.Null(e.AssinaturaSobrando));
    }

    [Fact]
    public async Task A_cobranca_diz_quanto_entrou_e_trocar_de_cartao_nao_e_pagamento()
    {
        static string Cobranca(string id, string valor, int minuto, string moeda = "USD") =>
            "{\"id\":\"" + id + "\",\"subscription_id\":\"sub_1\",\"billed_at\":\"" + Hora(minuto)
            + "\",\"details\":{\"totals\":{\"grand_total\":\"" + valor + "\",\"currency_code\":\"" + moeda + "\"}}}";

        // A cobrança da primeira compra costuma chegar antes da assinatura.
        await AbertaAsync("txn_sub_1");
        await AvisarAsync("evt_t1", "transaction.completed", Cobranca("txn_sub_1", "9900", 1));
        await ComprarAsync();
        await AvisarAsync("evt_t2", "transaction.completed", Cobranca("txn_cartao", "0", 9));

        var atual = await AtualAsync();
        Assert.Equal((99m, DateTimeOffset.Parse(Hora(1))), (atual.ValorUltimaCobrancaUsd, atual.UltimoPagamentoEm));

        // Em outra moeda não dá para chamar de dólar.
        await AvisarAsync("evt_t3", "transaction.completed", Cobranca("txn_renovacao", "51234", 10, "BRL"));
        Assert.Null((await AtualAsync()).ValorUltimaCobrancaUsd);
    }

    [Fact]
    public async Task Aviso_de_outro_assunto_fica_so_registrado()
    {
        await AvisarAsync("evt_1", "customer.updated", "{\"id\":\"ctm_1\",\"items\":\"nada a ver\"}");

        Assert.False(Assert.Single(await AvisosAsync()).Processado);
        Assert.Null(WebhookPaddle.Ler("{\"data\":{}}"));
        Assert.Null(WebhookPaddle.Ler("isto não é JSON"));
    }

    // -------------------------------------------------------------------------- trocar

    [Fact]
    public async Task Trocar_muda_no_Paddle_e_aqui_sem_esperar_o_aviso()
    {
        await ComprarAsync();
        _paddle.Responder(Previa("22900"));
        _paddle.Responder(Resposta(
            Assinatura("sub_1", "active", 10, (UltimateMensal, 1), (PessoaMensal, 3))));

        var dto = Corpo(await Controller().TrocarPlano(
            new TrocaDePlanoRequest(Ultimate, CicloCobranca.Mensal, 18), default));

        Assert.Equal(("ULTIMATE", 18), (dto.Plano.Codigo, dto.AssentosContratados));
        var (rota, corpo) = _paddle.Pedidos[^1];
        Assert.Equal("PATCH subscriptions/sub_1", rota);
        Assert.Contains("\"on_payment_failure\":\"prevent_change\"", corpo);
        Assert.Contains($"{{\"price_id\":\"{PessoaMensal}\",\"quantity\":3}}", corpo);
    }

    [Theory]
    [InlineData("charge", 45.5, 0)]
    [InlineData("credit", 0, 45.5)]
    public async Task A_previa_diz_se_cobra_ou_devolve_e_nao_muda_nada(string acao, decimal cobra, decimal credito)
    {
        await ComprarAsync();
        _paddle.Responder(Previa("19900", acao, "4550"));

        var previa = Corpo(await Controller().PreverTroca(
            new TrocaDePlanoRequest(Ultimate, CicloCobranca.Mensal, 15), default));

        Assert.Equal((cobra, credito, 199m), (previa.CobrarAgora, previa.Credito, previa.Cotacao.Total));
        Assert.Equal("PATCH subscriptions/sub_1/preview", Assert.Single(_paddle.Pedidos).Rota);
        Assert.Equal(Platinum, (await AtualAsync()).PlanoId);
    }

    [Fact]
    public async Task Troca_que_cobraria_outro_preco_para_antes_de_cobrar()
    {
        await ComprarAsync();
        // O id da pessoa a mais aponta para o preço errado, e na troca não há tela do Paddle no
        // meio para alguém perceber.
        _paddle.Responder(Previa("48900"));

        Assert.Equal("PRECO_DIVERGENTE", await RecusaAsync(() => Controller().TrocarPlano(
            new TrocaDePlanoRequest(Ultimate, CicloCobranca.Mensal, 18), default)));

        Assert.Equal("PATCH subscriptions/sub_1/preview", Assert.Single(_paddle.Pedidos).Rota);
    }

    [Fact]
    public async Task Troca_que_nao_pode_ser_feita_diz_por_que()
    {
        Task Trocar(long plano, int pessoas) =>
            Controller().TrocarPlano(new TrocaDePlanoRequest(plano, CicloCobranca.Mensal, pessoas), default);

        Assert.Equal("SEM_ASSINATURA_PAGA", await RecusaAsync(() => Trocar(Platinum, 5)));

        await ComprarAsync("sub_1", 1, (PlatinumMensal, 1), (PessoaMensal, 2));
        await EquipeAsync(6);
        Assert.Equal("NADA_MUDOU", await RecusaAsync(() => Trocar(Platinum, 7)));
        // Cobrar por menos gente do que usa tiraria alguém sem dizer quem.
        Assert.Equal("ABAIXO_DO_EM_USO", await RecusaAsync(() => Trocar(Platinum, 5)));
        Assert.Empty(_paddle.Pedidos);

        _paddle.Responder(Previa("19900")).Recusar("subscription_payment_declined");
        Assert.Equal("PAGAMENTO_RECUSADO", await RecusaAsync(() => Trocar(Ultimate, 15)));
        Assert.Equal((Platinum, 7), ((await AtualAsync()).PlanoId, (await AtualAsync()).AssentosContratados));

        await AvisarAsync("evt_2", "subscription.updated",
            Assinatura("sub_1", "active", 2, (PlatinumMensal, 1), (PessoaMensal, 2))
                .Replace("\"scheduled_change\":null", "\"scheduled_change\":{\"action\":\"cancel\"}"));
        Assert.Equal("CANCELAMENTO_MARCADO", await RecusaAsync(() => Trocar(Ultimate, 15)));
    }

    [Fact]
    public async Task Reduzir_pessoas_reduz_o_que_o_Paddle_cobra()
    {
        await ComprarAsync("sub_1", 1, (PlatinumMensal, 1), (PessoaMensal, 4));
        await EquipeAsync(6);
        _paddle.Responder(Previa("10900")).Responder(Resposta(
            Assinatura("sub_1", "active", 10, (PlatinumMensal, 1), (PessoaMensal, 1))));

        // Pediu duas; a equipe tem seis.
        var dto = Corpo(await Controller().AlterarAssentos(new AlterarAssentosRequest(2), default));

        Assert.Equal(6, dto.AssentosContratados);
        Assert.Contains($"{{\"price_id\":\"{PessoaMensal}\",\"quantity\":1}}", _paddle.Pedidos[^1].Corpo);
    }

    [Theory]
    [InlineData(false, 9)] // o Paddle recusou: volta a ser o que era
    [InlineData(true, 6)] // caiu sem resposta, mas trocou: o aviso dele diz o número certo
    public async Task Ao_reduzir_ninguem_entra_enquanto_o_Paddle_responde(bool avisoNoMeio, int ficam)
    {
        await ComprarAsync("sub_1", 1, (PlatinumMensal, 1), (PessoaMensal, 4));
        var vagasNoMeio = 0;
        _paddle.NoMeio = async rota =>
        {
            if (rota == "PATCH subscriptions/sub_1")
            {
                vagasNoMeio = (await AtualAsync()).AssentosContratados;
                if (avisoNoMeio)
                {
                    await AvisarAsync("evt_2", "subscription.updated",
                        Assinatura("sub_1", "active", 2, (PlatinumMensal, 1), (PessoaMensal, 1)));
                }
            }
        };
        _paddle.Responder(Previa("10900")).Cair();

        await RecusaAsync(() => Controller().TrocarPlano(
            new TrocaDePlanoRequest(Platinum, CicloCobranca.Mensal, 6), default));

        Assert.Equal((6, ficam), (vagasNoMeio, (await AtualAsync()).AssentosContratados));
    }

    [Fact]
    public async Task Desistir_de_cancelar_tira_o_cancelamento_marcado()
    {
        Assert.Equal("SEM_ASSINATURA_PAGA", await RecusaAsync(() => Controller().ContinuarAssinando(default)));
        await ComprarAsync();
        Assert.Equal("NADA_MUDOU", await RecusaAsync(() => Controller().ContinuarAssinando(default)));

        await AvisarAsync("evt_2", "subscription.updated",
            Assinatura("sub_1", "active", 2, (PlatinumMensal, 1))
                .Replace("\"scheduled_change\":null", "\"scheduled_change\":{\"action\":\"cancel\"}"));
        Assert.True((await AtualAsync()).CancelamentoAgendado);

        _paddle.Responder(Resposta(Assinatura("sub_1", "active", 3, (PlatinumMensal, 1))));
        var dto = Corpo(await Controller().ContinuarAssinando(default));

        Assert.False(dto.CancelamentoAgendado);
        Assert.Equal(("PATCH subscriptions/sub_1", "{\"scheduled_change\":null}"), Assert.Single(_paddle.Pedidos));
    }

    [Fact]
    public async Task Gerenciar_busca_os_enderecos_na_hora()
    {
        Assert.Equal("SEM_ASSINATURA_PAGA", await RecusaAsync(() => Controller().Gerenciar(default)));

        await ComprarAsync();
        _paddle.Responder(Resposta(Assinatura("sub_1", "active", 1, (PlatinumMensal, 1))));

        Assert.Equal(new GerenciarAssinaturaDto("https://paddle/cartao", "https://paddle/cancelar"),
            Corpo(await Controller().Gerenciar(default)));
    }

    // ------------------------------------------------------------------------ gratuito

    [Fact]
    public async Task Parada_a_empresa_de_uma_pessoa_segue_no_gratuito()
    {
        await ComprarAsync();
        Assert.Equal("ASSINATURA_VALENDO", await RecusaAsync(() => Controller().FicarNoGratuito(null, default)));

        await AvisarAsync("evt_2", "subscription.paused", Assinatura("sub_1", "paused", 2));
        await EquipeAsync(2);
        Assert.Equal("EQUIPE_NAO_CABE", await RecusaAsync(() => Controller().FicarNoGratuito(null, default)));

        (await _db.Usuarios.OrderBy(u => u.Id).LastAsync()).Ativo = false;
        await _db.SaveChangesAsync();
        // Pausada, ela voltaria a cobrar um dia: é cancelada no Paddle antes.
        _paddle.Responder(Resposta("{}"));
        var dto = Corpo(await Controller().FicarNoGratuito(null, default));

        Assert.Equal(("BASIC", 1, true, false),
            (dto.Plano.Codigo, dto.AssentosContratados, dto.LiberaAcesso, dto.CobradaPeloPaddle));
        Assert.Equal("POST subscriptions/sub_1/cancel", Assert.Single(_paddle.Pedidos).Rota);

        // O aviso daquele cancelamento chega depois, e não para quem já está no gratuito.
        await AvisarAsync("evt_3", "subscription.canceled", Assinatura("sub_1", "canceled", 3));
        Assert.True((await AtualAsync()).LiberaAcesso);
    }

    [Fact]
    public async Task Parada_o_administrador_segue_sozinho_no_gratuito_e_os_outros_perdem_o_acesso()
    {
        await ComprarAsync();
        await EquipeAsync(3);
        await AvisarAsync("evt_2", "subscription.canceled", Assinatura("sub_1", "canceled", 2));
        var ids = await _db.Usuarios.OrderBy(u => u.Id).Select(u => u.Id).ToListAsync();
        foreach (var id in ids)
        {
            _db.RefreshTokens.Add(new RefreshToken
            {
                UsuarioId = id, TokenHash = $"h{id}", ExpiraEm = DateTimeOffset.UtcNow.AddDays(1), ProdutoOrigem = "x",
            });
        }
        await _db.SaveChangesAsync();
        var acessos = new CacheDeAcesso();
        acessos.Guardar(1, ids[2], new AcessoDoUsuario(true, new[] { "*" }));
        var controller = _paddle.Controller(_db, _contexto, _cache, Chaves(), acessos);

        // Quem só cuida da assinatura não tira o acesso dos administradores.
        controller.ControllerContext = ContextoDoController.Com(ids[0], "assinatura.alterar");
        Assert.Equal("SO_ADMINISTRADOR",
            await RecusaAsync(() => controller.FicarNoGratuito(new FicarNoGratuitoRequest(true), default)));

        controller.ControllerContext = ContextoDoController.Com(ids[0], "*");
        var dto = Corpo(await controller.FicarNoGratuito(new FicarNoGratuitoRequest(true), default));

        Assert.Equal(("BASIC", 1, true), (dto.Plano.Codigo, dto.AssentosEmUso, dto.LiberaAcesso));
        Assert.Equal(ids[0], (await _db.Usuarios.SingleAsync(u => u.Ativo)).Id);
        // Saem de todos os aparelhos, e já na próxima requisição.
        Assert.Equal(ids[0], (await _db.RefreshTokens.SingleAsync(t => t.RevogadoEm == null)).UsuarioId);
        Assert.False(acessos.TentarObter(1, ids[2], out _));
    }

    [Fact]
    public async Task Compra_que_entra_enquanto_a_empresa_vai_para_o_gratuito_vale_mais()
    {
        await ComprarAsync();
        await AvisarAsync("evt_2", "subscription.paused", Assinatura("sub_1", "paused", 2));
        // Outra aba pagou de novo enquanto esta cancelava a antiga no Paddle.
        _paddle.Responder(Resposta("{}")).Responder(Resposta("{}"));
        _paddle.NoMeio = async _ =>
        {
            _paddle.NoMeio = null;
            await ComprarAsync("sub_2", 3);
        };

        Assert.Equal("ASSINATURA_VALENDO", await RecusaAsync(() => Controller().FicarNoGratuito(null, default)));

        Assert.Equal((Platinum, "sub_2"), ((await AtualAsync()).PlanoId, (await AtualAsync()).PaddleSubscriptionId));
    }

    // ------------------------------------------------------------------------- vitrine

    [Fact]
    public async Task A_vitrine_cota_para_o_numero_de_pessoas_e_diz_o_que_esta_a_venda()
    {
        var vitrine = Corpo(await Controller().Vitrine(SemCanal, 7));

        var platinum = vitrine.Planos.Single(p => p.Codigo == "PLATINUM");
        Assert.Equal((119m, 1188m), (platinum.Mensal.Total, platinum.Anual.Total));
        Assert.True(platinum is { Cabe: true, AVenda: true, Gratuito: false, SobConsulta: false });

        var basic = vitrine.Planos.Single(p => p.Codigo == "BASIC");
        Assert.True(basic is { Cabe: false, AVenda: false, Gratuito: true });
        // Falta o preço anual do Ultimate no Paddle: dizer que está à venda levaria a um erro.
        Assert.False(vitrine.Planos.Single(p => p.Codigo == "ULTIMATE").AVenda);

        Assert.Equal(1000, Corpo(await Controller().Vitrine(SemCanal, int.MaxValue)).Pessoas);
        Assert.Equal(1, Corpo(await Controller().Vitrine(SemCanal, -3)).Pessoas);
        Assert.All(Corpo(await Controller(new Dictionary<string, string?>()).Vitrine(SemCanal)).Planos,
            p => Assert.False(p.AVenda));
    }

    /// <summary>Nem quem compra nem quem já paga pode ler que sai um e-mail que ninguém manda.</summary>
    [Fact]
    public async Task O_lembrete_por_email_so_e_anunciado_com_canal_de_envio()
    {
        async Task<(bool NaVitrine, bool NoPlano)> AnunciaAsync(IEnviadorDeLembrete enviador)
        {
            var vitrine = Corpo(await Controller().Vitrine(enviador));
            var doPlano = Corpo(await Controller().Recursos(enviador, CancellationToken.None));
            return (
                vitrine.Recursos.Single(r => r.Chave == CatalogoRecursos.LembreteEmail).Disponivel,
                doPlano.SelectMany(g => g.Recursos)
                    .Single(r => r.Chave == CatalogoRecursos.LembreteEmail).Disponivel);
        }

        Assert.Equal((false, false), await AnunciaAsync(SemCanal));
        Assert.Equal((true, true), await AnunciaAsync(new EnviadorDeTeste()));
    }

    private static readonly IEnviadorDeLembrete SemCanal =
        new EnviadorDeLembreteEmLog(NullLogger<EnviadorDeLembreteEmLog>.Instance);
}
