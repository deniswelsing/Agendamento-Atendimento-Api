using AgendamentoAtendimento.Domain.Agenda;
using AgendamentoAtendimento.Domain.Assinaturas;
using AgendamentoAtendimento.Domain.Auditoria;
using AgendamentoAtendimento.Domain.Catalogo;
using AgendamentoAtendimento.Domain.Clientes;
using AgendamentoAtendimento.Domain.MultiTenancy;
using AgendamentoAtendimento.Domain.Pacotes;
using AgendamentoAtendimento.Domain.Usuarios;
using AgendamentoAtendimento.Domain.Vendas;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AgendamentoAtendimento.Infrastructure.Persistencia.Configuracoes;

/// <summary>
/// Filtro dos índices únicos em entidades com exclusão lógica: uma linha já excluída não
/// pode continuar segurando a chave (um e-mail removido precisa poder ser cadastrado de novo).
/// </summary>
internal static class Indices
{
    public const string SomenteAtivos = "excluido = false";
}

public class TenantConfig : IEntityTypeConfiguration<Tenant>
{
    public void Configure(EntityTypeBuilder<Tenant> b)
    {
        b.Property(t => t.Slug).HasMaxLength(60).IsRequired();
        b.Property(t => t.NomeEmpresa).HasMaxLength(200).IsRequired();
        b.Property(t => t.Documento).HasMaxLength(20);
        b.Property(t => t.Moeda).HasMaxLength(3).IsRequired();
        b.Property(t => t.FusoHorario).HasMaxLength(60).IsRequired();
        b.Property(t => t.IdiomaPadrao).HasMaxLength(10).IsRequired();
        b.Property(t => t.ReferenciaExterna).HasMaxLength(64);
        // Inteiro, como os outros enums do esquema: o valor é estável e o nome não.
        b.Property(t => t.ModoDeOcupacao).HasConversion<int>().IsRequired();
        b.Property(t => t.LimiteDiarioDeAtendimentos).IsRequired();
        b.Property(t => t.LimiteDiarioPorPessoa).IsRequired();
        b.HasIndex(t => t.Slug).IsUnique();
        b.HasIndex(t => t.ReferenciaExterna);
    }
}

public class PerfilConfig : IEntityTypeConfiguration<Perfil>
{
    public void Configure(EntityTypeBuilder<Perfil> b)
    {
        b.Property(p => p.Nome).HasMaxLength(80).IsRequired();
        b.Property(p => p.Descricao).HasMaxLength(300);
        b.HasIndex(p => new { p.TenantId, p.Nome }).IsUnique().HasFilter(Indices.SomenteAtivos);
        b.HasMany(p => p.Permissoes).WithOne(x => x.Perfil!).HasForeignKey(x => x.PerfilId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class PerfilPermissaoConfig : IEntityTypeConfiguration<PerfilPermissao>
{
    public void Configure(EntityTypeBuilder<PerfilPermissao> b)
    {
        b.Property(p => p.Permissao).HasMaxLength(80).IsRequired();
        b.HasIndex(p => new { p.TenantId, p.PerfilId, p.Permissao }).IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}

public class UsuarioConfig : IEntityTypeConfiguration<Usuario>
{
    public void Configure(EntityTypeBuilder<Usuario> b)
    {
        b.Property(u => u.Nome).HasMaxLength(150).IsRequired();
        b.Property(u => u.Email).HasMaxLength(200).IsRequired();
        b.Property(u => u.SenhaHash).HasMaxLength(400);
        // Token de concorrência, como na rotação do refresh: dois aceites do mesmo convite ao
        // mesmo tempo não gravam os dois.
        b.Property(u => u.TokenConvite).HasMaxLength(120).IsConcurrencyToken();
        b.Property(u => u.FotoUrl).HasMaxLength(500);
        b.Property(u => u.UltimoLoginIp).HasMaxLength(64);
        b.HasIndex(u => new { u.TenantId, u.Email }).IsUnique().HasFilter(Indices.SomenteAtivos);
        b.HasOne(u => u.Perfil).WithMany(p => p.Usuarios).HasForeignKey(u => u.PerfilId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class RefreshTokenConfig : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> b)
    {
        b.Property(t => t.TokenHash).HasMaxLength(128).IsRequired();
        b.Property(t => t.ProdutoOrigem).HasMaxLength(60).IsRequired();
        b.Property(t => t.CriadoPorIp).HasMaxLength(64);
        // A rotação grava `revogado_em` só se ele ainda estiver vazio: dois refreshes com o
        // mesmo token ao mesmo tempo (duas abas, um retry) passavam os dois pela leitura e
        // saíam com dois pares válidos a partir de um token só. Com o token de concorrência,
        // o segundo UPDATE não acha a linha e a renovação dele é recusada.
        b.Property(t => t.RevogadoEm).IsConcurrencyToken();
        b.HasIndex(t => t.TokenHash).IsUnique().HasFilter(Indices.SomenteAtivos);
        b.HasOne(t => t.Usuario).WithMany().HasForeignKey(t => t.UsuarioId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class ClienteConfig : IEntityTypeConfiguration<Cliente>
{
    public void Configure(EntityTypeBuilder<Cliente> b)
    {
        b.Property(c => c.Nome).HasMaxLength(150);
        b.Property(c => c.Sobrenome).HasMaxLength(150);
        b.Property(c => c.RazaoSocial).HasMaxLength(250);
        b.Property(c => c.NomeFantasia).HasMaxLength(250);
        b.Property(c => c.InscricaoEstadual).HasMaxLength(30);
        b.Property(c => c.Responsavel).HasMaxLength(150);
        b.Property(c => c.Documento).HasMaxLength(20);
        b.Property(c => c.Email).HasMaxLength(200);
        b.Property(c => c.Telefone).HasMaxLength(30);
        b.Property(c => c.Celular).HasMaxLength(30);
        b.Property(c => c.WhatsApp).HasMaxLength(30);
        b.Property(c => c.Logradouro).HasMaxLength(250);
        b.Property(c => c.Numero).HasMaxLength(20);
        b.Property(c => c.Complemento).HasMaxLength(120);
        b.Property(c => c.Bairro).HasMaxLength(120);
        b.Property(c => c.Municipio).HasMaxLength(120);
        b.Property(c => c.Estado).HasMaxLength(60);
        b.Property(c => c.Pais).HasMaxLength(60);
        b.Property(c => c.Cep).HasMaxLength(20);
        b.Property(c => c.FotoUrl).HasMaxLength(500);
        b.Ignore(c => c.NomeExibicao);
        b.HasIndex(c => new { c.TenantId, c.Documento });
        b.HasIndex(c => new { c.TenantId, c.Tipo });
    }
}

public class ItemCatalogoConfig : IEntityTypeConfiguration<ItemCatalogo>
{
    public void Configure(EntityTypeBuilder<ItemCatalogo> b)
    {
        b.Property(i => i.Nome).HasMaxLength(200).IsRequired();
        b.Property(i => i.Descricao).HasMaxLength(1000);
        b.Property(i => i.Categoria).HasMaxLength(120);
        b.Property(i => i.CodigoDeBarras).HasMaxLength(60);
        b.Property(i => i.ImagemUrl).HasMaxLength(500);
        b.Ignore(i => i.Agendavel);
        b.HasIndex(i => new { i.TenantId, i.Tipo, i.Ativo });
    }
}

public class EntradaListaDeEsperaConfig : IEntityTypeConfiguration<EntradaListaDeEspera>
{
    public void Configure(EntityTypeBuilder<EntradaListaDeEspera> b)
    {
        b.Property(e => e.Status).HasConversion<int>().IsRequired();
        b.Property(e => e.Observacao).HasMaxLength(500);
        b.Ignore(e => e.NaFila);
        b.HasOne(e => e.Cliente).WithMany().HasForeignKey(e => e.ClienteId)
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne(e => e.ItemCatalogo).WithMany().HasForeignKey(e => e.ItemCatalogoId)
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne(e => e.Responsavel).WithMany().HasForeignKey(e => e.ResponsavelId)
            .OnDelete(DeleteBehavior.SetNull);
        // O agendamento pode ser cancelado e apagado sem levar a espera junto: ela é o
        // registro de que alguém quis, e isso continua verdade.
        b.HasOne(e => e.Agendamento).WithMany().HasForeignKey(e => e.AgendamentoId)
            .OnDelete(DeleteBehavior.SetNull);
        // A varredura da fila quando abre vaga: serviço + data, entre quem ainda espera.
        b.HasIndex(e => new { e.TenantId, e.Status, e.ItemCatalogoId, e.DataDesejada });
        // Duas esperas iguais da mesma pessoa seriam dois lugares na fila para um cliente.
        b.HasIndex(e => new { e.TenantId, e.ClienteId, e.ItemCatalogoId, e.DataDesejada })
            .IsUnique()
            .HasFilter("excluido = false AND status IN (1, 2)");
    }
}

public class TurnoConfig : IEntityTypeConfiguration<Turno>
{
    public void Configure(EntityTypeBuilder<Turno> b)
    {
        b.Property(t => t.Nome).HasMaxLength(60).IsRequired();
        b.Property(t => t.Cor).HasMaxLength(9);
        b.Ignore(t => t.MinutosUteis);
        b.Ignore(t => t.Janela);
        // Dois turnos com o mesmo nome na mesma empresa seriam indistinguíveis na escala.
        b.HasIndex(t => new { t.TenantId, t.Nome }).IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}

public class ConfiguracaoDeLembreteConfig : IEntityTypeConfiguration<ConfiguracaoDeLembrete>
{
    public void Configure(EntityTypeBuilder<ConfiguracaoDeLembrete> b)
    {
        b.Property(c => c.Canal).HasConversion<int>().IsRequired();
        // Uma configuração por empresa: duas dariam duas respostas para a mesma pergunta.
        b.HasIndex(c => c.TenantId).IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}

public class LembreteDeAgendamentoConfig : IEntityTypeConfiguration<LembreteDeAgendamento>
{
    public void Configure(EntityTypeBuilder<LembreteDeAgendamento> b)
    {
        b.Property(l => l.Tipo).HasConversion<int>().IsRequired();
        b.Property(l => l.Canal).HasConversion<int>().IsRequired();
        b.Property(l => l.Status).HasConversion<int>().IsRequired();
        b.Property(l => l.Destino).HasMaxLength(200).IsRequired();
        b.Property(l => l.Erro).HasMaxLength(500);
        b.HasOne(l => l.Agendamento).WithMany().HasForeignKey(l => l.AgendamentoId)
            .OnDelete(DeleteBehavior.Cascade);
        // A varredura da fila: o que está pendente e já venceu.
        b.HasIndex(l => new { l.TenantId, l.Status, l.QuandoEnviar });
        // Um aviso de cada tipo por agendamento — é o que impede mandar dois lembretes
        // do mesmo atendimento quando ele é remarcado duas vezes.
        b.HasIndex(l => new { l.AgendamentoId, l.Tipo })
            .IsUnique()
            .HasFilter("excluido = false AND status = 1");
    }
}

public class HorarioStaffTurnoConfig : IEntityTypeConfiguration<HorarioStaff>
{
    public void Configure(EntityTypeBuilder<HorarioStaff> b)
    {
        b.Ignore(h => h.InicioEfetivo);
        b.Ignore(h => h.FimEfetivo);
        b.Ignore(h => h.PausaInicioEfetiva);
        b.Ignore(h => h.PausaFimEfetiva);
        // Apagar o turno não pode apagar a escala: a linha volta ao horário livre dela.
        b.HasOne(h => h.Turno).WithMany().HasForeignKey(h => h.TurnoId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}

public class AgendamentoConfig : IEntityTypeConfiguration<Agendamento>
{
    public void Configure(EntityTypeBuilder<Agendamento> b)
    {
        // O pacote que este atendimento consome. Restrict: apagar o vínculo por baixo
        // deixaria o saldo do pacote contando um atendimento que ninguém acha.
        b.HasIndex(a => new { a.TenantId, a.PacoteClienteId, a.PacoteCiclo });
        b.Property(a => a.Observacoes).HasMaxLength(1000);
        b.Property(a => a.LocalAtendimento).HasMaxLength(250);
        b.Property(a => a.MotivoCancelamento).HasMaxLength(500);
        b.Property(a => a.CodigoPublico).HasMaxLength(20);
        b.Ignore(a => a.DuracaoMinutos);
        b.HasOne(a => a.Cliente).WithMany().HasForeignKey(a => a.ClienteId)
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne(a => a.Responsavel).WithMany().HasForeignKey(a => a.ResponsavelId)
            .OnDelete(DeleteBehavior.SetNull);
        b.HasMany(a => a.Itens).WithOne(i => i.Agendamento!).HasForeignKey(i => i.AgendamentoId)
            .OnDelete(DeleteBehavior.Cascade);
        // A consulta mais quente da agenda: período + responsável.
        b.HasIndex(a => new { a.TenantId, a.Inicio });
        b.HasIndex(a => new { a.TenantId, a.ResponsavelId, a.Inicio });
        // O código é o que protege a consulta e o cancelamento de quem não tem conta.
        // Único para que dois clientes nunca caiam no agendamento um do outro.
        b.HasIndex(a => a.CodigoPublico)
            .IsUnique()
            .HasFilter("codigo_publico IS NOT NULL AND excluido = false");
    }
}

public class AgendamentoItemConfig : IEntityTypeConfiguration<AgendamentoItem>
{
    public void Configure(EntityTypeBuilder<AgendamentoItem> b)
    {
        b.Property(i => i.Nome).HasMaxLength(200).IsRequired();
        b.HasOne(i => i.ItemCatalogo).WithMany().HasForeignKey(i => i.ItemCatalogoId)
            .OnDelete(DeleteBehavior.Restrict);
        // Quem presta ESTE serviço. Sair do time não apaga o histórico do agendamento.
        b.HasOne(i => i.Responsavel).WithMany().HasForeignKey(i => i.ResponsavelId)
            .OnDelete(DeleteBehavior.SetNull);
        b.HasIndex(i => new { i.TenantId, i.ResponsavelId });
    }
}

public class HorarioFuncionamentoConfig : IEntityTypeConfiguration<HorarioFuncionamento>
{
    public void Configure(EntityTypeBuilder<HorarioFuncionamento> b)
    {
        b.Property(h => h.TipoDia).HasMaxLength(30).IsRequired();
        b.HasIndex(h => new { h.TenantId, h.DiaDaSemana }).IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}

public class ExcecaoHorarioFuncionamentoConfig : IEntityTypeConfiguration<ExcecaoHorarioFuncionamento>
{
    public void Configure(EntityTypeBuilder<ExcecaoHorarioFuncionamento> b)
    {
        b.Property(e => e.Motivo).HasMaxLength(250);
        b.HasIndex(e => new { e.TenantId, e.Data }).IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}

public class HorarioStaffConfig : IEntityTypeConfiguration<HorarioStaff>
{
    public void Configure(EntityTypeBuilder<HorarioStaff> b)
    {
        b.HasOne(h => h.Usuario).WithMany().HasForeignKey(h => h.UsuarioId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(h => new { h.TenantId, h.UsuarioId, h.DiaDaSemana }).IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}

public class ExcecaoHorarioStaffConfig : IEntityTypeConfiguration<ExcecaoHorarioStaff>
{
    public void Configure(EntityTypeBuilder<ExcecaoHorarioStaff> b)
    {
        b.Property(e => e.Motivo).HasMaxLength(250);
        b.HasOne(e => e.Usuario).WithMany().HasForeignKey(e => e.UsuarioId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(e => new { e.TenantId, e.UsuarioId, e.Data });
    }
}

public class ExecutorDeServicoConfig : IEntityTypeConfiguration<ExecutorDeServico>
{
    public void Configure(EntityTypeBuilder<ExecutorDeServico> b)
    {
        b.HasOne(e => e.ItemCatalogo).WithMany().HasForeignKey(e => e.ItemCatalogoId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasOne(e => e.Usuario).WithMany().HasForeignKey(e => e.UsuarioId)
            .OnDelete(DeleteBehavior.Cascade);
        // A mesma pessoa não entra duas vezes no mesmo serviço.
        b.HasIndex(e => new { e.TenantId, e.ItemCatalogoId, e.UsuarioId })
            .IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}

public class ConfiguracaoPaginaPublicaConfig : IEntityTypeConfiguration<ConfiguracaoPaginaPublica>
{
    public void Configure(EntityTypeBuilder<ConfiguracaoPaginaPublica> b)
    {
        b.Property(c => c.Slug).HasMaxLength(60).IsRequired();
        b.Property(c => c.TituloPublico).HasMaxLength(200);
        b.Property(c => c.Mensagem).HasMaxLength(1000);
        b.Property(c => c.Endereco).HasMaxLength(300);
        b.Property(c => c.TelefoneContato).HasMaxLength(30);
        // O slug é a chave do endereço público: precisa ser único no sistema inteiro,
        // não por tenant — dois iguais apontariam para empresas diferentes.
        b.HasIndex(c => c.Slug).IsUnique().HasFilter(Indices.SomenteAtivos);
        // Uma página por empresa.
        b.HasIndex(c => c.TenantId).IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}

public class VendaConfig : IEntityTypeConfiguration<Venda>
{
    public void Configure(EntityTypeBuilder<Venda> b)
    {
        b.Property(v => v.Observacao).HasMaxLength(1000);
        b.Ignore(v => v.SaldoAberto);
        b.Ignore(v => v.TotalComissao);
        b.HasOne(v => v.Vendedor).WithMany().HasForeignKey(v => v.VendedorId)
            .OnDelete(DeleteBehavior.SetNull);
        b.HasOne(v => v.Cliente).WithMany().HasForeignKey(v => v.ClienteId)
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne(v => v.Agendamento).WithMany().HasForeignKey(v => v.AgendamentoId)
            .OnDelete(DeleteBehavior.SetNull);
        b.HasMany(v => v.Itens).WithOne(i => i.Venda!).HasForeignKey(i => i.VendaId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasMany(v => v.Pagamentos).WithOne(p => p.Venda!).HasForeignKey(p => p.VendaId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(v => new { v.TenantId, v.CriadoEm });
        b.HasIndex(v => new { v.TenantId, v.Status });
    }
}

public class VendaItemConfig : IEntityTypeConfiguration<VendaItem>
{
    public void Configure(EntityTypeBuilder<VendaItem> b)
    {
        b.Property(i => i.Nome).HasMaxLength(200).IsRequired();
        b.Property(i => i.Quantidade).HasColumnType("numeric(18,3)");
        b.Ignore(i => i.TotalBruto);
        b.Ignore(i => i.TotalLiquido);
        b.Ignore(i => i.ComissaoValor);
        b.HasOne(i => i.ItemCatalogo).WithMany().HasForeignKey(i => i.ItemCatalogoId)
            .OnDelete(DeleteBehavior.Restrict);
        // Quem leva a comissão deste item. Sair do time não apaga o histórico da venda.
        b.HasOne(i => i.Vendedor).WithMany().HasForeignKey(i => i.VendedorId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}

public class FormaPagamentoConfig : IEntityTypeConfiguration<FormaPagamento>
{
    public void Configure(EntityTypeBuilder<FormaPagamento> b)
    {
        b.Property(f => f.Nome).HasMaxLength(80).IsRequired();
        b.Property(f => f.Codigo).HasMaxLength(30).IsRequired();
        b.HasIndex(f => new { f.TenantId, f.Codigo }).IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}

public class PagamentoConfig : IEntityTypeConfiguration<Pagamento>
{
    public void Configure(EntityTypeBuilder<Pagamento> b)
    {
        b.Property(p => p.Autorizacao).HasMaxLength(120);
        b.Property(p => p.Observacao).HasMaxLength(500);
        b.Property(p => p.Nsu).HasMaxLength(60);
        b.Property(p => p.Bandeira).HasMaxLength(40);
        b.Property(p => p.UltimosDigitos).HasMaxLength(4);
        b.Property(p => p.AdquirenteChave).HasMaxLength(40);
        b.Property(p => p.MotivoEstorno).HasMaxLength(500);
        b.Ignore(p => p.DivergenciaDaTaxa);
        b.Ignore(p => p.Estornado);
        b.HasOne(p => p.FormaPagamento).WithMany().HasForeignKey(p => p.FormaPagamentoId)
            .OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(p => new { p.TenantId, p.Status });
        // A conciliação procura pelo NSU: é por ele que a transação é achada no extrato.
        b.HasIndex(p => new { p.TenantId, p.Nsu });
    }
}

public class CobrancaConfig : IEntityTypeConfiguration<Cobranca>
{
    public void Configure(EntityTypeBuilder<Cobranca> b)
    {
        b.Property(c => c.ChaveIdempotencia).HasMaxLength(80).IsRequired();
        b.Property(c => c.AdquirenteChave).HasMaxLength(40);
        b.Property(c => c.TerminalSerie).HasMaxLength(60);
        b.Property(c => c.Nsu).HasMaxLength(60);
        b.Property(c => c.CodigoAutorizacao).HasMaxLength(120);
        b.Property(c => c.Bandeira).HasMaxLength(40);
        b.Property(c => c.UltimosDigitos).HasMaxLength(4);
        b.Property(c => c.TransacaoExternaId).HasMaxLength(120);
        b.Property(c => c.PixCopiaECola).HasMaxLength(2000);
        b.Property(c => c.MotivoRecusa).HasMaxLength(300);
        b.Ignore(c => c.EstaAberta);

        b.HasOne(c => c.Venda).WithMany().HasForeignKey(c => c.VendaId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasOne(c => c.FormaPagamento).WithMany().HasForeignKey(c => c.FormaPagamentoId)
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne(c => c.Pagamento).WithMany().HasForeignKey(c => c.PagamentoId)
            .OnDelete(DeleteBehavior.SetNull);

        // É este índice que impede a cobrança dupla: a mesma chave nunca abre duas.
        b.HasIndex(c => new { c.TenantId, c.ChaveIdempotencia })
            .IsUnique().HasFilter(Indices.SomenteAtivos);
        b.HasIndex(c => new { c.TenantId, c.VendaId, c.Status });
    }
}

public class PlanoConfig : IEntityTypeConfiguration<Plano>
{
    public void Configure(EntityTypeBuilder<Plano> b)
    {
        b.Property(p => p.Codigo).HasMaxLength(40).IsRequired();
        b.Property(p => p.Nome).HasMaxLength(80).IsRequired();
        b.Property(p => p.Descricao).HasMaxLength(500);
        b.Property(p => p.Recursos).HasMaxLength(2000);
        b.Property(p => p.PaddlePriceIdMensal).HasMaxLength(100);
        b.Property(p => p.PaddlePriceIdAnual).HasMaxLength(100);
        b.Property(p => p.PlayProductId).HasMaxLength(100);
        b.Property(p => p.PlayBasePlanIdMensal).HasMaxLength(100);
        b.Property(p => p.PlayBasePlanIdAnual).HasMaxLength(100);
        b.Ignore(p => p.Gratuito);
        b.HasIndex(p => p.Codigo).IsUnique();
    }
}

public class AssinaturaConfig : IEntityTypeConfiguration<Assinatura>
{
    public void Configure(EntityTypeBuilder<Assinatura> b)
    {
        b.Property(a => a.MotivoCancelamento).HasMaxLength(500);
        b.Property(a => a.PaddleSubscriptionId).HasMaxLength(100);
        b.Property(a => a.PaddleCustomerId).HasMaxLength(100);
        b.Property(a => a.PlayPurchaseTokenPlano).HasMaxLength(400);
        b.Property(a => a.PlayPurchaseTokenAssentos).HasMaxLength(400);
        b.Property(a => a.GerenciamentoUrl).HasMaxLength(500);
        b.Ignore(a => a.LiberaAcesso);
        b.Ignore(a => a.CobradaPeloPaddle);
        b.HasOne(a => a.Tenant).WithMany().HasForeignKey(a => a.TenantId)
            .OnDelete(DeleteBehavior.Cascade);
        b.HasOne(a => a.Plano).WithMany().HasForeignKey(a => a.PlanoId)
            .OnDelete(DeleteBehavior.Restrict);
        b.HasMany(a => a.Produtos).WithOne(p => p.Assinatura!).HasForeignKey(p => p.AssinaturaId)
            .OnDelete(DeleteBehavior.Cascade);
        // Um tenant tem uma assinatura corrente; o histórico fica em EventoGateway.
        b.HasIndex(a => a.TenantId).IsUnique();
        b.HasIndex(a => a.PaddleSubscriptionId);
    }
}

public class AssinaturaProdutoConfig : IEntityTypeConfiguration<AssinaturaProduto>
{
    public void Configure(EntityTypeBuilder<AssinaturaProduto> b)
    {
        b.Property(p => p.ProdutoChave).HasMaxLength(60).IsRequired();
        b.HasIndex(p => new { p.AssinaturaId, p.ProdutoChave }).IsUnique();
    }
}

public class EventoGatewayConfig : IEntityTypeConfiguration<EventoGateway>
{
    public void Configure(EntityTypeBuilder<EventoGateway> b)
    {
        b.Property(e => e.EventoExternoId).HasMaxLength(200).IsRequired();
        b.Property(e => e.Tipo).HasMaxLength(100).IsRequired();
        b.Property(e => e.Payload).HasColumnType("jsonb").IsRequired();
        b.Property(e => e.Erro).HasMaxLength(2000);
        b.Property(e => e.AssinaturaSobrando).HasMaxLength(100);
        // Chave de idempotência: webhook reentregue não processa duas vezes.
        b.HasIndex(e => new { e.Gateway, e.EventoExternoId }).IsUnique();
    }
}

public class AuditLogConfig : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> b)
    {
        b.Property(a => a.Entidade).HasMaxLength(120).IsRequired();
        b.Property(a => a.ChaveEntidade).HasMaxLength(60).IsRequired();
        b.Property(a => a.Operacao).HasMaxLength(10).IsRequired();
        b.Property(a => a.Produto).HasMaxLength(60);
        b.Property(a => a.Ip).HasMaxLength(64);
        b.Property(a => a.Alteracoes).HasColumnType("jsonb");
        b.HasIndex(a => new { a.TenantId, a.CriadoEm });
    }
}

public class PacoteModeloConfig : IEntityTypeConfiguration<PacoteModelo>
{
    public void Configure(EntityTypeBuilder<PacoteModelo> b)
    {
        b.Property(p => p.Nome).HasMaxLength(120).IsRequired();
        b.Property(p => p.Descricao).HasMaxLength(500);
        b.Property(p => p.Preco).HasPrecision(18, 2);
        b.Property(p => p.Recorrencia).HasConversion<int>().IsRequired();
        b.Ignore(p => p.Itens);
        b.HasMany<PacoteModeloItem>().WithOne(i => i.PacoteModelo)
            .HasForeignKey(i => i.PacoteModeloId).OnDelete(DeleteBehavior.Cascade);
        // Dois modelos com o mesmo nome deixariam quem vende escolhendo no escuro.
        b.HasIndex(p => new { p.TenantId, p.Nome }).IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}

public class PacoteModeloItemConfig : IEntityTypeConfiguration<PacoteModeloItem>
{
    public void Configure(EntityTypeBuilder<PacoteModeloItem> b)
    {
        b.HasOne(i => i.ItemCatalogo).WithMany().HasForeignKey(i => i.ItemCatalogoId)
            .OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(i => new { i.TenantId, i.PacoteModeloId, i.ItemCatalogoId })
            .IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}

public class PacoteConfig : IEntityTypeConfiguration<Pacote>
{
    public void Configure(EntityTypeBuilder<Pacote> b)
    {
        b.Property(p => p.Nome).HasMaxLength(120).IsRequired();
        b.Property(p => p.PrecoPorCliente).HasPrecision(18, 2);
        b.Property(p => p.Recorrencia).HasConversion<int>().IsRequired();
        b.Property(p => p.Status).HasConversion<int>().IsRequired();
        b.Ignore(p => p.EhRecorrente);
        b.Ignore(p => p.ValorPorAtendimento);
        b.Ignore(p => p.ValorExatoPorAtendimento);
        b.Ignore(p => p.Itens);
        b.Ignore(p => p.Clientes);
        b.HasOne(p => p.PacoteModelo).WithMany().HasForeignKey(p => p.PacoteModeloId)
            .OnDelete(DeleteBehavior.SetNull);
        b.HasMany<PacoteItem>().WithOne(i => i.Pacote)
            .HasForeignKey(i => i.PacoteId).OnDelete(DeleteBehavior.Cascade);
        b.HasMany<PacoteCliente>().WithOne(c => c.Pacote)
            .HasForeignKey(c => c.PacoteId).OnDelete(DeleteBehavior.Cascade);
        // A varredura diária do job: quem está ativo e vence por aí.
        b.HasIndex(p => new { p.TenantId, p.Status, p.FimDoCicloAtual });
    }
}

public class PacoteItemConfig : IEntityTypeConfiguration<PacoteItem>
{
    public void Configure(EntityTypeBuilder<PacoteItem> b)
    {
        b.HasOne(i => i.ItemCatalogo).WithMany().HasForeignKey(i => i.ItemCatalogoId)
            .OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(i => new { i.TenantId, i.PacoteId, i.ItemCatalogoId })
            .IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}

public class PacoteClienteConfig : IEntityTypeConfiguration<PacoteCliente>
{
    public void Configure(EntityTypeBuilder<PacoteCliente> b)
    {
        b.Property(c => c.DiaDaSemana).HasConversion<int?>();
        b.Ignore(c => c.Ciclos);
        b.HasOne(c => c.Cliente).WithMany().HasForeignKey(c => c.ClienteId)
            .OnDelete(DeleteBehavior.Restrict);
        b.HasOne(c => c.ResponsavelPreferido).WithMany()
            .HasForeignKey(c => c.ResponsavelPreferidoId).OnDelete(DeleteBehavior.SetNull);
        b.HasMany<CicloDoCliente>().WithOne(x => x.PacoteCliente)
            .HasForeignKey(x => x.PacoteClienteId).OnDelete(DeleteBehavior.Cascade);
        // Um cliente num pacote só: duas bolsas de sessões para a mesma pessoa não teriam
        // como decidir de qual sai o atendimento de hoje. O índice é parcial nos ativos
        // porque quem saiu de um pacote pode entrar em outro.
        b.HasIndex(c => new { c.TenantId, c.ClienteId })
            .IsUnique().HasFilter("excluido = false AND ativo = true");
        b.HasIndex(c => new { c.TenantId, c.PacoteId });
    }
}

public class CicloDoClienteConfig : IEntityTypeConfiguration<CicloDoCliente>
{
    public void Configure(EntityTypeBuilder<CicloDoCliente> b)
    {
        b.Property(c => c.EstornoValor).HasPrecision(18, 2);
        b.Ignore(c => c.Total);
        b.Ignore(c => c.Disponivel);
        // Um ciclo por número, por cliente: dois saldos do mesmo ciclo discordariam.
        b.HasIndex(c => new { c.TenantId, c.PacoteClienteId, c.Ciclo })
            .IsUnique().HasFilter(Indices.SomenteAtivos);
    }
}
