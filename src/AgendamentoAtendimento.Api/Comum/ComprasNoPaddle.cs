using System.Text.Json;
using AgendamentoAtendimento.Api.Contratos;
using AgendamentoAtendimento.Domain.Assinaturas;
using AgendamentoAtendimento.Infrastructure.Persistencia;
using AgendamentoAtendimento.Infrastructure.Servicos;
using AgendamentoAtendimento.Infrastructure.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace AgendamentoAtendimento.Api.Comum;

/// <summary>
/// A venda da assinatura pelo Paddle: abrir a compra, trocar de plano e aplicar o que ele
/// avisa.
///
/// Duas regras valem aqui dentro inteiro. A empresa nunca fica com duas assinaturas cobrando:
/// com uma em pé, muda-se a que existe. E o que ela recebe sai dos itens que o Paddle diz que
/// foram pagos, nunca do que o navegador contou.
/// </summary>
public sealed class ComprasNoPaddle
{
    /// <summary>
    /// Quanto tempo a empresa segue usando depois de um pagamento recusado, enquanto o Paddle
    /// tenta de novo. É o mesmo prazo do PetShop.Route.
    /// </summary>
    public static readonly TimeSpan PeriodoDeGraca = TimeSpan.FromDays(7);

    /// <summary>
    /// O Paddle dá 5 segundos para a resposta de um aviso, e a consulta feita no meio dele não
    /// pode gastar todos.
    /// </summary>
    private static readonly TimeSpan EsperaNoAviso = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Com que tipo a compra aberta aqui fica registrada, ao lado dos avisos. `Processado` diz
    /// que ela não está mais em aberto: virou assinatura ou deu lugar a outra.
    /// </summary>
    private const string CompraAberta = "compra.aberta";

    private readonly AppDbContext _db;
    private readonly ContextoAtual _contexto;
    private readonly AssinaturaService _assinaturas;
    private readonly ClientePaddle _paddle;
    private readonly ConfiguracaoDoPaddle _config;
    private readonly ILogger<ComprasNoPaddle> _log;

    public ComprasNoPaddle(
        AppDbContext db, ContextoAtual contexto, AssinaturaService assinaturas, ClientePaddle paddle,
        ConfiguracaoDoPaddle config, ILogger<ComprasNoPaddle> log)
    {
        _db = db;
        _contexto = contexto;
        _assinaturas = assinaturas;
        _paddle = paddle;
        _config = config;
        _log = log;
    }

    /// <summary>O que foi comprado. `Pessoas` é o total: as que o plano inclui mais as adicionais.</summary>
    private sealed record Compra(Plano Plano, CicloCobranca Ciclo, int Pessoas);

    // ------------------------------------------------------------------------- comprar

    /// <summary>
    /// Abre a compra no Paddle e devolve o endereço onde pagar. Nada muda aqui: quem libera o
    /// plano é o aviso de que o pagamento entrou.
    /// </summary>
    public async Task<PaddleCheckoutDto> AbrirAsync(
        long planoId, CicloCobranca ciclo, int pessoas, CancellationToken ct)
    {
        ExigirConfiguracao();
        var atual = await AtualAsync(ct);
        ExigirSemAtraso(atual);
        if (atual.CobradaPeloPaddle)
        {
            throw new RegraDeNegocioException(
                "Esta empresa já tem uma assinatura paga. Para mudar de plano, use a tela de assinatura do painel: "
                + "ela troca a que existe, sem cobrar duas vezes.", "JA_ASSINA");
        }

        if (atual is { Gateway: GatewayPagamento.GooglePlay, LiberaAcesso: true })
        {
            throw new RegraDeNegocioException(
                "A assinatura desta empresa é paga pelo Google Play. Cancele-a lá antes de assinar por aqui.",
                "JA_ASSINA");
        }

        var emUso = await _assinaturas.AssentosEmUsoAsync(ct);
        var compra = await ConferirAsync(planoId, ciclo, Math.Max(pessoas, emUso), emUso, ct);
        var itens = ItensDe(compra);
        await using var trava = await _db.TentarTravarCompraAsync(ct)
            ?? throw new RegraDeNegocioException(
                "Uma compra desta empresa está sendo aberta agora. Espere um instante e tente de novo.",
                "COMPRA_ABRINDO");
        await EncerrarCompraAbertaAsync(atual, ct);
        var transacao = await _paddle.CriarTransacaoAsync(itens, atual.TenantId, _config.PaginaDePagamento, ct);

        ConferirPreco(compra, transacao.Detalhes?.Totais, transacao.Id);
        if (transacao is not { Id: { Length: > 0 } id, Checkout.Url: { Length: > 0 } endereco })
        {
            _log.LogError("O Paddle criou {Transacao} sem endereço de pagamento: falta o link padrão na conta.", transacao.Id);
            throw new RegraDeNegocioException(
                "O sistema de pagamento não abriu a tela de pagar. Nada foi cobrado.", "PADDLE_RECUSOU");
        }

        // É por este registro que o pagamento é reconhecido quando o aviso chega. O token que
        // abre a tela de pagar é público: qualquer um monta uma compra no próprio navegador e
        // escreve nela o número de outra empresa, e essa não está aqui.
        await _assinaturas.RegistrarEventoAsync(
            GatewayPagamento.Paddle, id, CompraAberta,
            JsonSerializer.Serialize(new { plano = compra.Plano.Codigo, ciclo = $"{compra.Ciclo}", pessoas = compra.Pessoas }),
            atual.TenantId, ct);
        await trava.ConfirmarAsync(ct);
        return new PaddleCheckoutDto(endereco, id);
    }

    /// <summary>
    /// Uma compra aberta por vez: quem deixou o pagamento aberto em outra aba e recomeçou só
    /// consegue pagar a última. Pagas as duas, uma das assinaturas é cancelada sozinha, mas o
    /// dinheiro dela só volta à mão, pelo painel do Paddle.
    /// </summary>
    private async Task EncerrarCompraAbertaAsync(Assinatura atual, CancellationToken ct)
    {
        var abertas = await _db.EventosGateway
            .Where(e => e.TenantId == atual.TenantId && e.Gateway == GatewayPagamento.Paddle
                && e.Tipo == CompraAberta && !e.Processado)
            .ToListAsync(ct);
        foreach (var aberta in abertas)
        {
            var compra = await CompraNoPaddleAsync(aberta.EventoExternoId, ct);
            if (compra is { Status: "paid" or "completed" } && !await JaRendeuAsync(compra, atual, ct))
            {
                throw new RegraDeNegocioException(
                    "Acabou de entrar um pagamento desta empresa. Espere um minuto e confira o plano: se ele não "
                    + "mudar, fale com a gente antes de pagar de novo.", "PAGAMENTO_ENTRANDO");
            }

            if (compra is { Status: "draft" or "ready" })
            {
                await _paddle.CancelarTransacaoAsync(aberta.EventoExternoId, ct);
            }

            Encerrar(aberta, "Deu lugar a outra compra.");
            await _db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Nula quando o Paddle não a tem: a chave passou a ser de outra conta dele, e a compra
    /// antiga não pode travar as novas. Qualquer outra recusa sobe: sem saber da anterior, abrir
    /// mais uma deixaria dois links cobrando.
    /// </summary>
    private async Task<TransacaoPaddle?> CompraNoPaddleAsync(string transacaoId, CancellationToken ct)
    {
        try
        {
            return await _paddle.ObterTransacaoAsync(transacaoId, ct);
        }
        catch (RegraDeNegocioException ex) when (ex.Codigo == ClientePaddle.NaoAchou)
        {
            return null;
        }
    }

    /// <summary>
    /// A compra paga já deu a assinatura que tinha de dar? Ou é a que a empresa tem aqui, ou é
    /// uma que já acabou. Fora disso o aviso ainda está a caminho, e ela vai valer.
    /// </summary>
    private async Task<bool> JaRendeuAsync(TransacaoPaddle paga, Assinatura atual, CancellationToken ct) =>
        paga.AssinaturaId is { } assinaturaId
        && (assinaturaId == atual.PaddleSubscriptionId
            || (await _paddle.ObterAssinaturaAsync(assinaturaId, ct)).Status == "canceled");

    private static void Encerrar(EventoGateway compra, string? motivo)
    {
        compra.Processado = true;
        compra.ProcessadoEm = DateTimeOffset.UtcNow;
        compra.Erro = motivo;
    }

    /// <summary>
    /// O preço cobrado é o que a tela mostrou? Um id trocado na configuração cobraria outro
    /// valor, e só quem lesse o recibo descobriria. O imposto pode vir somado ou já dentro.
    /// </summary>
    private void ConferirPreco(Compra compra, TotaisPaddle? totais, string? onde)
    {
        var esperado = PrecificacaoAssinatura.Calcular(compra.Plano, compra.Ciclo, compra.Pessoas).Total;
        if (totais?.Moeda == "USD"
            && (DinheiroDoPaddle.Ler(totais.Total, "USD") == esperado
                || DinheiroDoPaddle.Ler(totais.SemImposto, "USD") == esperado))
        {
            return;
        }

        _log.LogError(
            "O preço no Paddle não é o da tabela: {Plano} {Ciclo} para {Pessoas} é US$ {Esperado}, e {Onde} cobra {Moeda} {Total}.",
            compra.Plano.Codigo, compra.Ciclo, compra.Pessoas, esperado, onde, totais?.Moeda, totais?.Total);
        throw new RegraDeNegocioException(
            "O preço no sistema de pagamento não confere com o desta tela. Nada foi cobrado.", "PRECO_DIVERGENTE");
    }

    // -------------------------------------------------------------------------- trocar

    /// <summary>Quanto a troca cobra agora e quanto passa a cobrar por ciclo. Não muda nada.</summary>
    public async Task<PreviaDaTrocaDto> PreverTrocaAsync(
        long planoId, CicloCobranca ciclo, int pessoas, CancellationToken ct)
    {
        var (atual, compra) = await ConferirTrocaAsync(planoId, ciclo, pessoas, ct);
        var previa = await PreverAsync(atual, compra, ct);

        var acerto = previa.Resumo?.Resultado;
        var moeda = acerto?.Moeda ?? previa.Moeda ?? "USD";
        var valor = DinheiroDoPaddle.Ler(acerto?.Valor, moeda) ?? 0m;
        var devolve = acerto?.Acao == "credit";
        return new PreviaDaTrocaDto(
            PrecificacaoAssinatura.Calcular(compra.Plano, compra.Ciclo, compra.Pessoas).ParaDto(),
            moeda, devolve ? 0m : valor, devolve ? valor : 0m, previa.ProximaCobranca);
    }

    /// <summary>
    /// Troca plano, ciclo e pessoas da assinatura que já existe. O Paddle cobra a diferença na
    /// hora; pagamento recusado deixa tudo como estava.
    /// </summary>
    public async Task TrocarAsync(
        long planoId, CicloCobranca ciclo, int pessoas, CancellationToken ct)
    {
        var (atual, compra) = await ConferirTrocaAsync(planoId, ciclo, pessoas, ct);
        // Só para conferir o preço: a troca cobra na hora, sem tela do Paddle no meio.
        await PreverAsync(atual, compra, ct);

        (int Vagas, DateTimeOffset? Estado)? antes = compra.Pessoas < atual.AssentosContratados
            ? await ReduzirVagasAsync(atual, compra.Pessoas, ct) : null;
        try
        {
            // Daqui em diante vai até o fim, mesmo que a pessoa feche a tela.
            var trocada = await _paddle.TrocarAsync(
                atual.PaddleSubscriptionId!, ItensDe(compra), CancellationToken.None);
            await AplicarRespostaAsync(atual, trocada, compra);
        }
        catch (RegraDeNegocioException) when (antes is not null)
        {
            await DevolverVagasAsync(atual, antes.Value.Vagas, antes.Value.Estado);
            throw;
        }
    }

    /// <summary>
    /// Desfaz o cancelamento marcado para o fim do ciclo: a assinatura segue como estava, e
    /// volta a poder trocar de plano.
    /// </summary>
    public async Task ContinuarAsync(CancellationToken ct)
    {
        ExigirConfiguracao();
        var atual = await AtualAsync(ct);
        if (NoPaddle(atual) is not { } assinaturaId)
        {
            throw new RegraDeNegocioException(
                "Esta empresa não tem uma assinatura no Paddle.", "SEM_ASSINATURA_PAGA");
        }

        if (!atual.CancelamentoAgendado)
        {
            throw new RegraDeNegocioException("Não há cancelamento marcado.", "NADA_MUDOU");
        }

        await AplicarRespostaAsync(atual, await _paddle.ContinuarAsync(assinaturaId, ct), null);
    }

    private async Task<AssinaturaPaddle> PreverAsync(Assinatura atual, Compra compra, CancellationToken ct)
    {
        var previa = await _paddle.PreverTrocaAsync(atual.PaddleSubscriptionId!, ItensDe(compra), ct);
        ConferirPreco(compra, previa.DaquiEmDiante?.Totais, atual.PaddleSubscriptionId);
        return previa;
    }

    /// <summary>
    /// O teto menor vale antes de o Paddle responder. Sem isso, um convite aceito nesse meio
    /// tempo deixaria a equipe maior do que a que ela paga. Devolve como estava.
    /// </summary>
    private async Task<(int Vagas, DateTimeOffset? Estado)> ReduzirVagasAsync(
        Assinatura atual, int pessoas, CancellationToken ct)
    {
        await using var trava = await _db.TravarAssentosAsync(ct);
        ExigirQueCaiba(pessoas, await _assinaturas.AssentosEmUsoAsync(ct));
        await _db.Entry(atual).ReloadAsync(ct);
        var antes = (atual.AssentosContratados, atual.EstadoDoGatewayEm);
        atual.AssentosContratados = pessoas;
        await _db.SaveChangesAsync(ct);
        await trava.ConfirmarAsync(ct);
        return antes;
    }

    /// <summary>O Paddle não trocou. Se um aviso chegou no meio, o número certo é o dele.</summary>
    private async Task DevolverVagasAsync(Assinatura atual, int vagas, DateTimeOffset? estado)
    {
        await using var trava = await _db.TravarAssentosAsync(CancellationToken.None);
        await _db.Entry(atual).ReloadAsync(CancellationToken.None);
        if (atual.EstadoDoGatewayEm == estado)
        {
            atual.AssentosContratados = vagas;
            await _db.SaveChangesAsync(CancellationToken.None);
            await trava.ConfirmarAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Grava como a assinatura ficou depois de um pedido desta tela. Do lado de lá já está
    /// feito, então vai até o fim. O aviso do Paddle pode ter chegado antes desta resposta:
    /// relê, na fila da empresa, e só grava se ainda for novidade.
    /// </summary>
    private async Task AplicarRespostaAsync(Assinatura atual, AssinaturaPaddle resposta, Compra? compra)
    {
        await using var trava = await _db.TravarAssentosAsync(CancellationToken.None);
        await _db.Entry(atual).ReloadAsync(CancellationToken.None);
        if (NoPaddle(atual) == resposta.Id && !ChegouAtrasada(resposta, atual)
            && SituacaoDe(resposta.Status) is { } situacao)
        {
            await GravarAsync(atual, resposta, situacao, compra, CancellationToken.None);
        }

        await trava.ConfirmarAsync(CancellationToken.None);
        _assinaturas.Invalidar();
    }

    private async Task<(Assinatura Atual, Compra Compra)> ConferirTrocaAsync(
        long planoId, CicloCobranca ciclo, int pessoas, CancellationToken ct)
    {
        ExigirConfiguracao();
        var atual = await AtualAsync(ct);
        if (!atual.CobradaPeloPaddle)
        {
            throw new RegraDeNegocioException(
                "Esta empresa ainda não tem uma assinatura paga pelo Paddle para trocar.", "SEM_ASSINATURA_PAGA");
        }

        ExigirSemAtraso(atual);
        if (atual.CancelamentoAgendado)
        {
            throw new RegraDeNegocioException(
                "O cancelamento está marcado. Desfaça-o antes de mudar o plano.", "CANCELAMENTO_MARCADO");
        }

        var compra = await ConferirAsync(
            planoId, ciclo, pessoas, await _assinaturas.AssentosEmUsoAsync(ct), ct);
        if (planoId == atual.PlanoId && ciclo == atual.Ciclo && compra.Pessoas == atual.AssentosContratados)
        {
            throw new RegraDeNegocioException("É o plano que a empresa já tem.", "NADA_MUDOU");
        }

        return (atual, compra);
    }

    // ----------------------------------------------------------------------- gerenciar

    /// <summary>
    /// As páginas do Paddle para trocar o cartão e cancelar. São pedidas na hora de usar:
    /// valem por pouco tempo, e quem tiver o endereço entra.
    /// </summary>
    public async Task<GerenciarAssinaturaDto> GerenciarAsync(CancellationToken ct)
    {
        ExigirConfiguracao();
        var atual = await AtualAsync(ct);
        if (NoPaddle(atual) is not { } assinaturaId)
        {
            throw new RegraDeNegocioException(
                "Esta empresa não tem uma assinatura no Paddle para gerenciar.", "SEM_ASSINATURA_PAGA");
        }

        var paginas = (await _paddle.ObterAssinaturaAsync(assinaturaId, ct)).Paginas;
        return new GerenciarAssinaturaDto(paginas?.TrocarCartao, paginas?.Cancelar);
    }

    /// <summary>
    /// A assinatura parou, e a empresa prefere seguir no plano gratuito a pagar de novo. A Api
    /// não escolhe quem perde o acesso: ou a equipe já cabe nele, ou quem pede diz que fica só
    /// (<paramref name="soEste"/>), e os outros são desativados.
    /// </summary>
    public async Task FicarNoGratuitoAsync(long? soEste, CancellationToken ct)
    {
        var atual = await AtualAsync(ct);
        ExigirParada(atual);

        var gratuito = (await _db.Planos.Where(p => p.Ativo).OrderBy(p => p.Ordem).ToListAsync(ct))
            .FirstOrDefault(p => p.Gratuito)
            ?? throw new RegraDeNegocioException("Não há plano gratuito no momento.", "SEM_PLANO_GRATUITO");

        // Sem trava nos assentos: com a assinatura parada ninguém convida nem reativa.
        var emUso = await _assinaturas.AssentosEmUsoAsync(ct);
        var cabe = gratuito.Suporta(emUso);
        if (!cabe && soEste is null)
        {
            throw new RegraDeNegocioException(
                $"O plano {gratuito.Nome} é para {Pessoas(gratuito.LimiteUsuarios ?? 1)}, e a equipe tem {emUso}.",
                "EQUIPE_NAO_CABE");
        }

        // Pausada ou em atraso, ela ainda existe no Paddle e voltaria a cobrar.
        if (NoPaddle(atual) is { } assinaturaId)
        {
            await CancelarNoPaddleAsync(assinaturaId, ct);
        }

        // Uma compra paga em outra aba pode ter entrado enquanto isso, e vale mais que esta escolha.
        await using var trava = await _db.TravarAssentosAsync(ct);
        await _db.Entry(atual).ReloadAsync(ct);
        ExigirParada(atual);

        if (!cabe)
        {
            // Desativar, e não remover: a agenda e o histórico deles ficam, e a volta a um plano
            // pago é só reativar.
            var saem = await _db.Usuarios.Where(u => u.Ativo && u.OcupaAssento && u.Id != soEste).ToListAsync(ct);
            saem.ForEach(u => u.Ativo = false);
            await _db.RevogarSessoesAsync(saem.ConvertAll(u => u.Id), ct);
        }

        atual.PlanoId = gratuito.Id;
        atual.Plano = gratuito;
        atual.Gateway = GatewayPagamento.Manual;
        atual.Status = StatusAssinatura.Ativa;
        atual.AssentosContratados = gratuito.UsuariosIncluidos;
        atual.PaddleSubscriptionId = null;
        atual.EstadoDoGatewayEm = null;
        atual.InicioCicloAtual = atual.FimCicloAtual = atual.ProximaCobranca = atual.FimPeriodoDeGraca = null;
        atual.CancelamentoAgendado = false;
        await _db.SaveChangesAsync(ct);
        await trava.ConfirmarAsync(ct);
        _assinaturas.Invalidar();
    }

    private static void ExigirParada(Assinatura atual)
    {
        if (atual.LiberaAcesso)
        {
            throw new RegraDeNegocioException(
                "A assinatura está valendo. Para ir para o plano gratuito, cancele-a primeiro.",
                "ASSINATURA_VALENDO");
        }
    }

    // -------------------------------------------------------------------------- avisos

    /// <summary>
    /// Aplica um aviso do Paddle, já com a assinatura do cabeçalho conferida. Repetido, não
    /// faz nada.
    /// </summary>
    public async Task ReceberAsync(EventoPaddle evento, string corpo, CancellationToken ct)
    {
        // O aviso não tem usuário nem empresa no token. Ela vem da compra que esta Api abriu
        // ou, sem isso, da assinatura já ligada aqui. Aviso sem empresa é de outro produto da
        // mesma conta do Paddle, ou de uma compra que não saiu daqui: fica só registrado.
        var compraId = evento.TransacaoId;
        var tenantId = await EmpresaDaCompraAsync(compraId, ct)
            ?? await EmpresaDaAssinaturaAsync(evento.AssinaturaId, ct);
        if (tenantId is not null && evento is { Tipo: EventoPaddle.Nascimento, Assinatura: { } nascida })
        {
            evento = evento with { Assinatura = await ComoEstaAgoraAsync(nascida, ct) };
        }

        string? sobra;
        // Registrar e aplicar valem juntos ou não valem: com o aviso gravado antes, uma falha
        // no meio faria a reentrega parecer repetida, e a compra paga nunca seria aplicada.
        await using (var transacao = await _db.TravarGatewayAsync(evento.Id, ct))
        {
            var inedito = await _assinaturas.RegistrarEventoAsync(
                GatewayPagamento.Paddle, evento.Id, evento.Tipo, corpo, tenantId, ct);
            var registro = await RegistroAsync(evento.Id, ct);
            if (inedito && tenantId is { } tenant && evento.AssinaturaId is not null)
            {
                _contexto.AssumirTenant(tenant);
                // Os avisos de uma compra chegam juntos. Um por vez, para o mais velho enxergar
                // o que o mais novo gravou.
                await _db.TravarAssentosAsync(ct);
                if (await _assinaturas.ObterAtualAsync(ct) is { } atual)
                {
                    (registro.Erro, registro.AssinaturaSobrando) = await AplicarAsync(atual, evento, ct);
                    registro.AssinaturaId = atual.Id;
                    registro.Processado = registro.Erro is null;
                    registro.ProcessadoEm = DateTimeOffset.UtcNow;
                    if (evento.Tipo == EventoPaddle.Nascimento
                        && await CompraDe(compraId).FirstOrDefaultAsync(ct) is { } compra)
                    {
                        Encerrar(compra, null);
                    }

                    await _db.SaveChangesAsync(ct);
                }
            }

            // No repetido também: a entrega anterior pode ter parado antes de cancelá-la.
            sobra = registro.AssinaturaSobrando;
            await transacao.ConfirmarAsync(ct);
        }

        // Só agora, que está confirmado: quem leu no meio guardou o retrato antigo.
        _assinaturas.Invalidar();
        if (sobra is not null)
        {
            await CancelarSobraAsync(evento.Id, sobra);
        }
    }

    /// <summary>
    /// A assinatura que nasceu, como o Paddle a tem agora. Os avisos chegam fora de ordem, e o
    /// que veio dela antes deste não tinha onde ser aplicado: um cancelamento que passou na
    /// frente deixaria o plano liberado para sempre. Sem resposta, vale o que o aviso disse.
    /// </summary>
    private async Task<AssinaturaPaddle> ComoEstaAgoraAsync(AssinaturaPaddle nascida, CancellationToken ct)
    {
        using var prazo = CancellationTokenSource.CreateLinkedTokenSource(ct);
        prazo.CancelAfter(EsperaNoAviso);
        try
        {
            return await _paddle.ObterAssinaturaAsync(nascida.Id!, prazo.Token);
        }
        catch (Exception ex) when (
            ex is RegraDeNegocioException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return nascida;
        }
    }

    /// <summary>
    /// Devolve por que o aviso não foi aplicado (nulo quando foi) e a assinatura que, por
    /// causa dele, ficou sobrando no Paddle.
    /// </summary>
    private async Task<(string? Erro, string? Sobra)> AplicarAsync(
        Assinatura atual, EventoPaddle evento, CancellationToken ct)
    {
        if (evento.Assinatura is not { } nova)
        {
            return (AnotarCobranca(atual, evento.Cobranca!), null);
        }

        if (SituacaoDe(nova.Status) is not { } situacao)
        {
            return ($"Situação desconhecida: {nova.Status}.", null);
        }

        if (atual.Gateway == GatewayPagamento.Paddle && atual.PaddleSubscriptionId == nova.Id)
        {
            if (atual.Status == StatusAssinatura.Cancelada)
            {
                // No Paddle o cancelamento é definitivo. Contratar de novo vem com outro número.
                return ("A assinatura já estava cancelada quando este aviso chegou.", null);
            }

            if (ChegouAtrasada(nova, atual))
            {
                return ("Um aviso mais novo desta assinatura já tinha chegado.", null);
            }

            // Preço que não é mais o publicado (a tabela mudou depois da compra) não tira o
            // plano de quem já paga: o resto do aviso vale do mesmo jeito.
            await GravarAsync(atual, nova, situacao, await ReconhecerAsync(nova.Itens, ct), ct);
            return (null, null);
        }

        // É outra assinatura, e só o nascimento de uma toma o lugar da atual: qualquer outro
        // aviso é de uma antiga, que não derruba nem ressuscita nada.
        if (evento.Tipo != EventoPaddle.Nascimento || situacao != StatusAssinatura.Ativa)
        {
            return ("É de uma assinatura que não é a desta empresa agora.", null);
        }

        if (await ReconhecerAsync(nova.Itens, ct) is not { } compra || !compra.Plano.Suporta(compra.Pessoas))
        {
            _log.LogError(
                "A assinatura {Assinatura} do Paddle foi paga e não foi aplicada à empresa {Empresa}: os itens "
                + "não são de nenhum plano publicado, ou passam do limite dele.", nova.Id, atual.TenantId);
            return ("Os itens pagos não são de nenhum plano publicado, ou passam do limite dele.", null);
        }

        // Duas compras quase juntas (duas abas, dois administradores): fica a mais nova. Uma
        // pausada ou em atraso não disputa com a que acabou de ser paga.
        var anterior = NoPaddle(atual);
        if (anterior is not null && atual.Status == StatusAssinatura.Ativa && ChegouAtrasada(nova, atual))
        {
            return ("A empresa já tinha uma compra mais nova que esta.", nova.Id);
        }

        await GravarAsync(atual, nova, situacao, compra, ct);
        return (null, anterior);
    }

    /// <summary>
    /// Quanto e quando foi a última cobrança. Trocar de cartão também gera uma, de valor zero,
    /// que não é pagamento de nada.
    /// </summary>
    private static string? AnotarCobranca(Assinatura atual, TransacaoPaddle cobranca)
    {
        // A da primeira compra costuma chegar antes da própria assinatura.
        if (atual.CobradaPeloPaddle && atual.PaddleSubscriptionId != cobranca.AssinaturaId)
        {
            return "É cobrança de uma assinatura que não é a desta empresa agora.";
        }

        var totais = cobranca.Detalhes?.Totais;
        if (DinheiroDoPaddle.Ler(totais?.Cobrado, totais?.Moeda) is { } valor and > 0m)
        {
            atual.UltimoPagamentoEm = cobranca.CobradaEm ?? DateTimeOffset.UtcNow;
            atual.ValorUltimaCobrancaUsd = totais!.Moeda == "USD" ? valor : null;
        }

        return null;
    }

    private async Task GravarAsync(
        Assinatura atual, AssinaturaPaddle nova, StatusAssinatura situacao, Compra? compra, CancellationToken ct)
    {
        if (situacao == StatusAssinatura.Ativa && compra is not null)
        {
            var (aplicada, _) = await _assinaturas.AplicarCompraConfirmadaAsync(
                GatewayPagamento.Paddle, compra.Plano.Id, compra.Ciclo, compra.Pessoas, ct);
            if (!aplicada.Ok)
            {
                _log.LogError(
                    "A assinatura {Assinatura} do Paddle mudou para o que o plano não aceita, e a empresa {Empresa} "
                    + "ficou como estava: {Motivo}", nova.Id, atual.TenantId, aplicada.Mensagem);
            }

            if (await _assinaturas.AssentosEmUsoAsync(ct) is var emUso && emUso > atual.AssentosContratados)
            {
                // Quem perde o acesso é escolha da empresa, e não daqui.
                _log.LogWarning(
                    "A empresa {Empresa} tem {EmUso} pessoas ativas e paga por {Contratadas}.",
                    atual.TenantId, emUso, atual.AssentosContratados);
            }
        }

        atual.Gateway = GatewayPagamento.Paddle;
        atual.Status = situacao;
        atual.PaddleSubscriptionId = nova.Id;
        atual.PaddleCustomerId = nova.ClienteId ?? atual.PaddleCustomerId;
        atual.EstadoDoGatewayEm = nova.AtualizadaEm ?? DateTimeOffset.UtcNow;
        atual.InicioCicloAtual = nova.Periodo?.Inicio;
        atual.FimCicloAtual = nova.Periodo?.Fim;
        atual.ProximaCobranca = nova.ProximaCobranca;
        atual.CancelamentoAgendado = nova.MudancaMarcada?.Acao == "cancel";
        atual.CanceladaEm = situacao == StatusAssinatura.Cancelada ? atual.EstadoDoGatewayEm : null;
        // O prazo conta da primeira recusa: cada nova tentativa do Paddle avisa de novo.
        atual.FimPeriodoDeGraca = situacao == StatusAssinatura.EmPeriodoDeGraca
            ? atual.FimPeriodoDeGraca ?? atual.EstadoDoGatewayEm + PeriodoDeGraca : null;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A empresa ficou com outra. Sem cancelar esta, ela pagaria as duas todo mês. A recusa
    /// sobe de propósito: sem o 200 o Paddle entrega o aviso de novo, e aqui se tenta outra vez.
    /// </summary>
    private async Task CancelarSobraAsync(string eventoId, string assinaturaId)
    {
        try
        {
            // Sem o prazo do aviso: o Paddle desiste de esperar antes de o cancelamento terminar.
            await CancelarNoPaddleAsync(assinaturaId, CancellationToken.None);
        }
        catch (RegraDeNegocioException)
        {
            _log.LogError(
                "A assinatura {Assinatura} do Paddle ficou sobrando e não foi cancelada. A próxima entrega do aviso "
                + "tenta de novo. Se isto se repetir, cancele-a pelo painel do Paddle: a empresa está pagando duas.",
                assinaturaId);
            throw;
        }

        _log.LogWarning(
            "A assinatura {Assinatura} do Paddle foi cancelada: a empresa ficou com outra. "
            + "Se foi compra em dobro, falta devolver o valor pelo painel do Paddle.", assinaturaId);
        (await RegistroAsync(eventoId, CancellationToken.None)).AssinaturaSobrando = null;
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private Task<EventoGateway> RegistroAsync(string eventoId, CancellationToken ct) =>
        _db.EventosGateway.FirstAsync(
            e => e.Gateway == GatewayPagamento.Paddle && e.EventoExternoId == eventoId, ct);

    // ------------------------------------------------------------------------- comum

    private void ExigirConfiguracao()
    {
        if (!_config.Completa)
        {
            // Sem as chaves a Api não inventa um pagamento.
            throw new RegraDeNegocioException(
                "O pagamento pelo Paddle não está configurado nesta instalação.", "PADDLE_NAO_CONFIGURADO");
        }
    }

    private static void ExigirSemAtraso(Assinatura atual)
    {
        if (atual is { CobradaPeloPaddle: true, Status: StatusAssinatura.EmPeriodoDeGraca })
        {
            throw new RegraDeNegocioException(
                "Há uma cobrança em atraso. Atualize o cartão antes de mudar o plano.", "PAGAMENTO_ATRASADO");
        }
    }

    private static void ExigirQueCaiba(int pessoas, int emUso)
    {
        if (pessoas < emUso)
        {
            throw new RegraDeNegocioException(
                $"A equipe tem {Pessoas(emUso)}. Escolha ao menos esse número.", "ABAIXO_DO_EM_USO");
        }
    }

    /// <summary>Cancela na hora. A que já estava cancelada também é recusada, e era o que se queria.</summary>
    private async Task CancelarNoPaddleAsync(string assinaturaId, CancellationToken ct)
    {
        try
        {
            await _paddle.CancelarAgoraAsync(assinaturaId, ct);
        }
        catch (RegraDeNegocioException)
        {
            if ((await _paddle.ObterAssinaturaAsync(assinaturaId, ct)).Status != "canceled")
            {
                throw;
            }
        }
    }

    private async Task<Assinatura> AtualAsync(CancellationToken ct) =>
        await _assinaturas.ObterAtualAsync(ct)
        ?? throw new NaoEncontradoException("Esta empresa ainda não tem assinatura.");

    private async Task<Compra> ConferirAsync(
        long planoId, CicloCobranca ciclo, int pessoas, int emUso, CancellationToken ct)
    {
        var plano = await _db.Planos.FirstOrDefaultAsync(p => p.Id == planoId && p.Ativo, ct)
            ?? throw new NaoEncontradoException("Plano não encontrado.");
        ExigirQueCaiba(pessoas, emUso);
        if (!plano.Suporta(pessoas))
        {
            throw new RegraDeNegocioException(
                $"O plano {plano.Nome} aceita no máximo {plano.LimiteUsuarios} usuários.", "ACIMA_DO_LIMITE");
        }

        return new Compra(plano, ciclo, Math.Max(pessoas, plano.UsuariosIncluidos));
    }

    private List<ItemPaddle> ItensDe(Compra compra)
    {
        var preco = _config.PrecoDoPlano(compra.Plano, compra.Ciclo)
            ?? throw new RegraDeNegocioException(
                $"O plano {compra.Plano.Nome} não está publicado no Paddle.", "PLANO_SEM_PADDLE");
        var itens = new List<ItemPaddle> { new(preco, 1) };

        var adicionais = PrecificacaoAssinatura.AssentosAdicionais(compra.Plano, compra.Pessoas);
        if (adicionais > 0)
        {
            itens.Add(new ItemPaddle(
                _config.PrecoDaPessoaAdicional(compra.Ciclo)
                ?? throw new RegraDeNegocioException(
                    $"Por enquanto o plano {compra.Plano.Nome} é vendido só com as {compra.Plano.UsuariosIncluidos} "
                    + "pessoas que ele inclui.", "PESSOA_SEM_PADDLE"),
                adicionais));
        }

        return itens;
    }

    /// <summary>
    /// O caminho de volta de <see cref="ItensDe"/>: dos itens pagos para o plano. Um item que
    /// não se conhece deixa a conta inteira sem resposta: contar só os outros tiraria vagas que
    /// a empresa paga.
    /// </summary>
    private async Task<Compra?> ReconhecerAsync(IReadOnlyList<ItemCobrado>? itens, CancellationToken ct)
    {
        var pagos = (itens ?? Array.Empty<ItemCobrado>()).ToLookup(i => i.Preco?.Id, i => i.Quantidade);

        foreach (var plano in await _db.Planos.AsNoTracking().OrderBy(p => p.Ordem).ToListAsync(ct))
        {
            foreach (var ciclo in Enum.GetValues<CicloCobranca>())
            {
                if (_config.PrecoDoPlano(plano, ciclo) is { } preco && pagos.Contains(preco))
                {
                    var pessoa = _config.PrecoDaPessoaAdicional(ciclo);
                    return pagos.All(i => i.Key is not null && (i.Key == preco || i.Key == pessoa))
                        ? new Compra(plano, ciclo, plano.UsuariosIncluidos + pagos[pessoa].Sum())
                        : null;
                }
            }
        }

        return null;
    }

    private async Task<long?> EmpresaDaCompraAsync(string? transacaoId, CancellationToken ct) =>
        transacaoId is null
            ? null
            : await CompraDe(transacaoId).Select(e => e.TenantId).FirstOrDefaultAsync(ct);

    private IQueryable<EventoGateway> CompraDe(string? transacaoId) =>
        _db.EventosGateway.Where(
            e => e.Gateway == GatewayPagamento.Paddle && e.EventoExternoId == transacaoId && e.Tipo == CompraAberta);

    private async Task<long?> EmpresaDaAssinaturaAsync(string? assinaturaId, CancellationToken ct) =>
        assinaturaId is null
            ? null
            : await _db.Assinaturas.AsNoTracking()
                .Where(a => a.PaddleSubscriptionId == assinaturaId).Select(a => (long?)a.TenantId)
                .FirstOrDefaultAsync(ct);

    /// <summary>A assinatura desta empresa que ainda existe no Paddle, mesmo pausada ou em atraso.</summary>
    private static string? NoPaddle(Assinatura atual) =>
        atual.Gateway == GatewayPagamento.Paddle && atual.Status != StatusAssinatura.Cancelada
            ? atual.PaddleSubscriptionId : null;

    private static bool ChegouAtrasada(AssinaturaPaddle nova, Assinatura atual) =>
        nova.AtualizadaEm < atual.EstadoDoGatewayEm;

    private static StatusAssinatura? SituacaoDe(string? noPaddle) => noPaddle switch
    {
        "active" or "trialing" => StatusAssinatura.Ativa,
        "past_due" => StatusAssinatura.EmPeriodoDeGraca,
        "paused" => StatusAssinatura.Suspensa,
        "canceled" => StatusAssinatura.Cancelada,
        _ => null,
    };

    private static string Pessoas(int quantas) => quantas == 1 ? "1 pessoa" : $"{quantas} pessoas";
}
