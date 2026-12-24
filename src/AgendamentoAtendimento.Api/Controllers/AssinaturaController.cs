using System.Text;
using AgendamentoAtendimento.Api.Autenticacao;
using AgendamentoAtendimento.Api.Comum;
using AgendamentoAtendimento.Api.Contratos;
using AgendamentoAtendimento.Domain.Assinaturas;
using AgendamentoAtendimento.Domain.Usuarios;
using AgendamentoAtendimento.Infrastructure.Persistencia;
using AgendamentoAtendimento.Infrastructure.Servicos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace AgendamentoAtendimento.Api.Controllers;

/// <summary>
/// Assinatura da plataforma, compartilhada com o PetShop.Route. Todo preço sai daqui em
/// USD: o app exibe o número que este controller devolve.
/// </summary>
[Route("api/assinatura")]
public class AssinaturaController : ControllerBaseApi
{
    private readonly AppDbContext _db;
    private readonly AssinaturaService _assinaturas;
    private readonly IConfiguration _config;
    private readonly ConfiguracaoDoPaddle _paddle;
    private readonly ComprasNoPaddle _compras;
    private readonly CacheDeAcesso _acessos;

    public AssinaturaController(
        AppDbContext db, AssinaturaService assinaturas, IConfiguration config,
        ConfiguracaoDoPaddle paddle, ComprasNoPaddle compras, CacheDeAcesso acessos)
    {
        _db = db;
        _assinaturas = assinaturas;
        _config = config;
        _paddle = paddle;
        _compras = compras;
        _acessos = acessos;
    }

    /// <summary>
    /// Os planos para quem ainda não tem conta: a página de venda e a de criar conta mostram
    /// estes preços e estes recursos, já cotados para o número de pessoas pedido.
    /// </summary>
    [HttpGet("vitrine")]
    [AllowAnonymous]
    [EnableRateLimiting(LimitesDeAcesso.Publico)]
    [ResponseCache(Duration = 300)]
    public async Task<ActionResult<VitrineDto>> Vitrine(
        [FromServices] IEnviadorDeLembrete enviador, [FromQuery] int pessoas = 1, CancellationToken ct = default)
    {
        // O teto só evita uma conta sem sentido: nenhum plano com preço chega perto.
        pessoas = Math.Clamp(pessoas, 1, 1000);
        var planos = await PlanosAtivosAsync(ct);

        return Ok(new VitrineDto(
            "USD", pessoas,
            CatalogoRecursos.Todos
                .Select(r => new RecursoDaVitrineDto(
                    r.Chave, r.Nome, r.Grupo, r.Descricao, Existe(r.Chave, r.Disponivel, enviador))).ToList(),
            planos.Select(p => new PlanoDaVitrineDto(
                p.Id, p.Codigo, p.Nome, p.Descricao, p.UsuariosIncluidos, p.LimiteUsuarios,
                p.Gratuito, p.IsCustom || p.PrecoMensalUsd is null || p.PrecoAnualUsd is null,
                p.Suporta(pessoas), AVenda(p),
                PrecificacaoAssinatura.Calcular(p, CicloCobranca.Mensal, pessoas).ParaDto(),
                PrecificacaoAssinatura.Calcular(p, CicloCobranca.Anual, pessoas).ParaDto(),
                p.ChavesDeRecurso())).ToList()));
    }

    private bool AVenda(Plano plano) =>
        !plano.Gratuito && _paddle.Completa
        && _paddle.PrecoDoPlano(plano, CicloCobranca.Mensal) is not null
        && _paddle.PrecoDoPlano(plano, CicloCobranca.Anual) is not null;

    [HttpGet("planos")]
    [RequerPermissao("assinatura.ver")]
    public async Task<ActionResult<IReadOnlyList<PlanoDto>>> Planos(CancellationToken ct)
    {
        var planos = await _db.Planos
            .AsNoTracking().Where(p => p.Ativo).OrderBy(p => p.Ordem).ToListAsync(ct);

        // Cada plano já sai com o catálogo inteiro resolvido: o app mostra a mesma lista de
        // recursos em todos e só varia o visto e o cadeado.
        return Ok(planos.Select(p => p.ParaDto(planos)).ToList());
    }

    /// <summary>
    /// Recursos do catálogo resolvidos contra o plano atual: o que está incluso, o que está
    /// no cadeado e a partir de qual plano cada coisa entra.
    /// </summary>
    [HttpGet("recursos")]
    [Authorize]
    public async Task<ActionResult<IReadOnlyList<GrupoRecursosDto>>> Recursos(
        [FromServices] IEnviadorDeLembrete enviador, CancellationToken ct)
    {
        var planos = await _db.Planos
            .AsNoTracking().Where(p => p.Ativo).OrderBy(p => p.Ordem).ToListAsync(ct);

        var assinatura = await _assinaturas.ObterAtualAsync(ct);
        var plano = assinatura?.Plano ?? planos.FirstOrDefault();
        if (plano is null)
        {
            return Ok(new List<GrupoRecursosDto>());
        }

        var grupos = Mapeamentos.CatalogoPara(plano, planos)
            .Select(r => r with { Disponivel = Existe(r.Chave, r.Disponivel, enviador) })
            .GroupBy(r => r.Grupo)
            .Select(g => new GrupoRecursosDto(g.Key, g.ToList()))
            .ToList();

        return Ok(grupos);
    }

    /// <summary>
    /// O recurso funciona nesta instalação? Sem canal de envio o lembrete só vai para o log, e
    /// nem quem compra nem quem já paga pode ler que o e-mail sai.
    /// </summary>
    private static bool Existe(string chave, bool disponivel, IEnviadorDeLembrete enviador) =>
        disponivel && (chave != CatalogoRecursos.LembreteEmail || enviador is not EnviadorDeLembreteEmLog);

    [HttpGet("atual")]
    [RequerPermissao("assinatura.ver")]
    public async Task<ActionResult<AssinaturaDto>> Atual(CancellationToken ct)
    {
        var assinatura = NaoNulo(
            await _assinaturas.ObterAtualAsync(ct),
            "Esta empresa ainda não tem assinatura.");

        var emUso = await _assinaturas.AssentosEmUsoAsync(ct);
        var planos = await PlanosAtivosAsync(ct);
        return Ok(assinatura.ParaDto(emUso, planos));
    }

    /// <summary>
    /// Cotação oficial: preço do plano + US$ 10 por usuário além dos inclusos
    /// (US$ 120 no ciclo anual).
    /// </summary>
    [HttpPost("cotacao")]
    [RequerPermissao("assinatura.ver")]
    public async Task<ActionResult<CotacaoDto>> Cotar(CotacaoRequest req, CancellationToken ct)
    {
        var plano = NaoNulo(
            await _db.Planos.AsNoTracking().FirstOrDefaultAsync(p => p.Id == req.PlanoId, ct),
            "Plano não encontrado.");

        // A cotação é a promessa do checkout: cotar 40 assentos num plano que aceita 25
        // mostrava um preço que o checkout depois recusava.
        if (!plano.Suporta(req.Assentos))
        {
            throw new RegraDeNegocioException(
                $"O plano {plano.Nome} aceita no máximo {plano.LimiteUsuarios} usuários.",
                "ACIMA_DO_LIMITE");
        }

        var detalhe = await _assinaturas.CotarAsync(req.PlanoId, req.Ciclo, req.Assentos, ct)
            ?? throw new NaoEncontradoException("Plano não encontrado.");

        return Ok(detalhe.ParaDto());
    }

    /// <summary>
    /// Abre a compra no Paddle e devolve o endereço onde pagar. O plano só muda quando o
    /// aviso do Paddle chega: a tela de pagamento diz que pagou, mas quem sabe é ele.
    /// </summary>
    [HttpPost("paddle/checkout")]
    [RequerPermissao("assinatura.alterar")]
    public async Task<ActionResult<PaddleCheckoutDto>> CheckoutPaddle(
        PaddleCheckoutRequest req, CancellationToken ct) =>
        Ok(await _compras.AbrirAsync(req.PlanoId, req.Ciclo, req.Assentos, ct));

    /// <summary>
    /// O que a página de pagamento do painel precisa para abrir a tela do Paddle. É anônima
    /// porque o endereço pago pode ser aberto por quem não está com a sessão aberta.
    /// </summary>
    [HttpGet("paddle/pagina")]
    [AllowAnonymous]
    [EnableRateLimiting(LimitesDeAcesso.Publico)]
    public ActionResult<PaginaDePagamentoDto> PaginaDePagamento() =>
        _paddle is { Completa: true, TokenDoCliente: { } token }
            ? Ok(new PaginaDePagamentoDto(token, _paddle.Ambiente))
            : throw new RegraDeNegocioException(
                "O pagamento pelo Paddle não está configurado nesta instalação.", "PADDLE_NAO_CONFIGURADO");

    /// <summary>Quanto a troca de plano cobra agora, antes de a pessoa confirmar.</summary>
    [HttpPost("paddle/troca/previa")]
    [RequerPermissao("assinatura.alterar")]
    public async Task<ActionResult<PreviaDaTrocaDto>> PreverTroca(TrocaDePlanoRequest req, CancellationToken ct) =>
        Ok(await _compras.PreverTrocaAsync(req.PlanoId, req.Ciclo, req.Assentos, ct));

    /// <summary>
    /// Troca plano, ciclo ou número de pessoas de quem já paga pelo Paddle. A diferença é
    /// cobrada na hora, no cartão da assinatura.
    /// </summary>
    [HttpPost("paddle/troca")]
    [RequerPermissao("assinatura.alterar")]
    public async Task<ActionResult<AssinaturaDto>> TrocarPlano(TrocaDePlanoRequest req, CancellationToken ct)
    {
        await _compras.TrocarAsync(req.PlanoId, req.Ciclo, req.Assentos, ct);
        return Ok(await RelerAsync(ct));
    }

    /// <summary>Desfaz o cancelamento marcado para o fim do ciclo.</summary>
    [HttpPost("paddle/continuar")]
    [RequerPermissao("assinatura.alterar")]
    public async Task<ActionResult<AssinaturaDto>> ContinuarAssinando(CancellationToken ct)
    {
        await _compras.ContinuarAsync(ct);
        return Ok(await RelerAsync(ct));
    }

    /// <summary>Os endereços do Paddle para trocar o cartão e cancelar.</summary>
    [HttpGet("paddle/gerenciar")]
    [RequerPermissao("assinatura.alterar")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<GerenciarAssinaturaDto>> Gerenciar(CancellationToken ct) =>
        Ok(await _compras.GerenciarAsync(ct));

    /// <summary>
    /// Segue no plano gratuito quando a assinatura parou. Responde `EQUIPE_NAO_CABE` se há
    /// mais gente ativa do que ele aceita; com `soComigo`, um administrador segue sozinho e
    /// desativa os outros, porque a tela do time também parou.
    /// </summary>
    [HttpPost("gratuito")]
    [RequerPermissao("assinatura.alterar")]
    public async Task<ActionResult<AssinaturaDto>> FicarNoGratuito(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] FicarNoGratuitoRequest? req, CancellationToken ct)
    {
        var soComigo = req?.SoComigo == true;
        // Entre os outros há administradores, e a empresa não pode ficar sem nenhum.
        if (soComigo && !Permissoes.Permite(PermissoesDoUsuario, Permissoes.Coringa))
        {
            throw new RegraDeNegocioException(
                "Só um administrador pode tirar o acesso do resto do time.", "SO_ADMINISTRADOR");
        }

        await _compras.FicarNoGratuitoAsync(soComigo ? UsuarioId : null, ct);
        _acessos.InvalidarEmpresa(TenantId);
        return Ok(await RelerAsync(ct));
    }

    /// <summary>
    /// Recebe a compra feita no Google Play, valida com a Google Play Developer API e só
    /// então libera. O app confirma a compra no Play depois desta resposta.
    /// </summary>
    [HttpPost("google-play/confirmar")]
    [RequerPermissao("assinatura.alterar")]
    public async Task<ActionResult<AssinaturaDto>> ConfirmarPlay(
        PlayPurchaseRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.PurchaseToken))
        {
            throw new RegraDeNegocioException("purchaseToken é obrigatório.", "TOKEN_OBRIGATORIO");
        }

        if (string.IsNullOrWhiteSpace(_config["GooglePlay:ContaDeServicoJson"]))
        {
            throw new RegraDeNegocioException(
                "Integração com o Google Play não está configurada nesta instalação.",
                "PLAY_NAO_CONFIGURADO");
        }

        // O token só vale depois de validado com o Google; ver docs/INTEGRACOES.md.
        var validado = await ValidarCompraPlayAsync(req, ct);
        if (!validado)
        {
            throw new RegraDeNegocioException(
                "O Google não reconheceu esta compra.", "COMPRA_INVALIDA");
        }

        var assinatura = NaoNulo(await _assinaturas.ObterAtualAsync(ct), "Assinatura não encontrada.");

        // A compra de assento no Play é a quantidade de ADICIONAIS: o total contratado é
        // o que o plano inclui mais o que foi comprado. É um dos dois caminhos (o outro é
        // o webhook do Paddle) que aumentam assentos.
        assinatura.UltimoPagamentoEm = DateTimeOffset.UtcNow;
        ResultadoAssinatura resultado;
        if (string.Equals(req.TipoCompra, "ASSENTO", StringComparison.OrdinalIgnoreCase))
        {
            assinatura.PlayPurchaseTokenAssentos = req.PurchaseToken;
            var incluidos = assinatura.Plano?.UsuariosIncluidos ?? 1;
            (resultado, _) = await _assinaturas.AplicarCompraConfirmadaAsync(
                GatewayPagamento.GooglePlay, null, null, incluidos + Math.Max(0, req.Quantidade), ct);
        }
        else
        {
            assinatura.PlayPurchaseTokenPlano = req.PurchaseToken;
            (resultado, _) = await _assinaturas.AplicarCompraConfirmadaAsync(
                GatewayPagamento.GooglePlay, req.PlanoId, req.Ciclo, null, ct);
        }

        if (!resultado.Ok)
        {
            throw new RegraDeNegocioException(
                resultado.Mensagem ?? "Não foi possível aplicar a compra.", resultado.Motivo.ToString());
        }

        return Ok(await RelerAsync(ct));
    }

    /// <summary>
    /// Webhook do Paddle. É por aqui que a compra feita no checkout vira plano, ciclo e
    /// assentos, e que atraso, pausa e cancelamento chegam. A assinatura do cabeçalho
    /// `Paddle-Signature` é conferida com `Paddle:WebhookSecret`; sem segredo configurado a
    /// rota recusa tudo. Evento repetido (mesmo `event_id`) responde 200 sem reaplicar.
    /// </summary>
    [HttpPost("paddle/webhook")]
    [AllowAnonymous]
    // Lido inteiro antes de se saber de quem é. Um aviso tem poucos KB.
    [RequestSizeLimit(1024 * 1024)]
    public async Task<IActionResult> ReceberWebhookPaddle(CancellationToken ct)
    {
        using var leitor = new StreamReader(Request.Body, Encoding.UTF8);
        var corpo = await leitor.ReadToEndAsync(ct);

        if (!WebhookPaddle.AssinaturaValida(
                Request.Headers["Paddle-Signature"].FirstOrDefault(), corpo, _paddle.SegredoDoWebhook,
                DateTimeOffset.UtcNow))
        {
            return Unauthorized(new ErroApi("Assinatura do webhook inválida.", "WEBHOOK_INVALIDO"));
        }

        if (WebhookPaddle.Ler(corpo) is not { } evento)
        {
            return BadRequest(new ErroApi("Evento do Paddle ilegível.", "WEBHOOK_ILEGIVEL"));
        }

        await _compras.ReceberAsync(evento, corpo, ct);
        return Ok();
    }

    /// <summary>
    /// Reduz os assentos contratados (nunca abaixo dos em uso nem dos inclusos no plano). Com
    /// a assinatura no Paddle a redução vale lá também, senão ele seguiria cobrando por todos.
    /// Aumentar responde 402 `ASSENTOS_EXIGEM_PAGAMENTO`: assento a mais é compra, e entra
    /// pelo checkout do Paddle ou pelo Google Play.
    /// </summary>
    [HttpPut("assentos")]
    [RequerPermissao("assinatura.alterar")]
    public async Task<ActionResult<AssinaturaDto>> AlterarAssentos(
        AlterarAssentosRequest req, CancellationToken ct)
    {
        var atual = await _assinaturas.ObterAtualAsync(ct);
        if (atual is { CobradaPeloPaddle: true, Plano: { } plano } && req.Assentos < atual.AssentosContratados)
        {
            var piso = Math.Max(await _assinaturas.AssentosEmUsoAsync(ct), plano.UsuariosIncluidos);
            if (Math.Max(req.Assentos, piso) < atual.AssentosContratados)
            {
                await _compras.TrocarAsync(plano.Id, atual.Ciclo, Math.Max(req.Assentos, piso), ct);
            }
            return Ok(await RelerAsync(ct));
        }

        var (resultado, assinatura) = await _assinaturas.AlterarAssentosAsync(req.Assentos, ct);
        if (resultado.Motivo == MotivoRecusa.AssentosExigemPagamento)
        {
            throw new AssinaturaExigidaException(
                resultado.Mensagem ?? "Assentos adicionais precisam ser comprados.",
                resultado.Motivo, "ASSENTOS_EXIGEM_PAGAMENTO");
        }

        if (!resultado.Ok || assinatura is null)
        {
            throw new RegraDeNegocioException(
                resultado.Mensagem ?? "Não foi possível alterar os assentos.",
                resultado.Motivo.ToString());
        }

        var emUso = await _assinaturas.AssentosEmUsoAsync(ct);
        return Ok(assinatura.ParaDto(emUso, await PlanosAtivosAsync(ct)));
    }

    private Task<List<Plano>> PlanosAtivosAsync(CancellationToken ct) =>
        _db.Planos.AsNoTracking().Where(p => p.Ativo).OrderBy(p => p.Ordem).ToListAsync(ct);

    /// <summary>A assinatura como ficou, lida de novo: quem a mudou foi outro serviço.</summary>
    private async Task<AssinaturaDto> RelerAsync(CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var assinatura = NaoNulo(await _assinaturas.ObterAtualAsync(ct), "Assinatura não encontrada.");
        return assinatura.ParaDto(await _assinaturas.AssentosEmUsoAsync(ct), await PlanosAtivosAsync(ct));
    }

    private Task<bool> ValidarCompraPlayAsync(PlayPurchaseRequest req, CancellationToken ct)
    {
        _ = req;
        _ = ct;

        throw new RegraDeNegocioException(
            "A validação da compra no Google Play ainda não está implementada nesta instalação. " +
            "Configure GooglePlay:ContaDeServicoJson e implemente ValidarCompraPlayAsync.",
            "PLAY_NAO_IMPLEMENTADO");
    }
}
