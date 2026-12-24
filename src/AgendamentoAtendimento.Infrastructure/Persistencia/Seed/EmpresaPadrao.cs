using AgendamentoAtendimento.Domain.Agenda;
using AgendamentoAtendimento.Domain.Usuarios;
using AgendamentoAtendimento.Domain.Vendas;

namespace AgendamentoAtendimento.Infrastructure.Persistencia.Seed;

/// <summary>
/// Com o que uma empresa nasce: os perfis, a semana de funcionamento e as formas de
/// recebimento. É o mesmo ponto de partida para a demonstração e para quem abre a conta pelo
/// site — duas listas iguais em dois lugares acabariam diferentes.
/// </summary>
public static class EmpresaPadrao
{
    public const string PerfilAdministrador = "Administrador";

    public static IReadOnlyList<Perfil> Perfis()
    {
        var admin = new Perfil
        {
            Nome = PerfilAdministrador, DeSistema = true, Administrador = true,
            Descricao = "Acesso total ao tenant",
        };
        admin.Permissoes.Add(new PerfilPermissao { Permissao = Permissoes.Coringa });

        // A recepção: vê a agenda do time inteiro e fecha a venda do atendimento. O
        // `agenda.ver-todos` precisa estar aqui porque a migração que o criou só
        // alcança quem já existia — sem ele, um tenant novo nasceria com a agenda
        // estreita e um antigo com a agenda larga, sob o mesmo nome de perfil.
        var atendimento = new Perfil
        {
            Nome = "Atendimento", DeSistema = true,
            Descricao = "Agenda do time, clientes e fechamento da venda",
        };
        AtribuirPermissoes(atendimento, new[]
        {
            "dashboard.ver",
            "agenda.ver", "agenda.ver-todos", "agenda.criar", "agenda.editar", "agenda.concluir",
            "clientes.ver", "clientes.criar", "clientes.editar",
            "catalogo.ver",
            "vendas.ver", "vendas.criar", "vendas.editar", "vendas.finalizar",
            "horarios.ver",
        });

        // Quem atende e só isso: a própria agenda, e mover o atendimento de
        // "agendado" a "concluído". Sem `agenda.ver-todos` não vê o que não presta,
        // e sem `vendas.finalizar` a venda fica aberta para outra pessoa fechar.
        var soOSeu = new Perfil
        {
            Nome = "Atendimento (só o seu)", DeSistema = true,
            Descricao = "Vê só o que atende; inicia e conclui, sem fechar venda",
        };
        AtribuirPermissoes(soOSeu, new[] { "agenda.ver", "agenda.concluir" });

        var financeiro = new Perfil { Nome = "Financeiro", DeSistema = true, Descricao = "Vendas e recebimentos" };
        AtribuirPermissoes(financeiro, new[]
        {
            "dashboard.ver",
            "clientes.ver", "catalogo.ver",
            "vendas.ver", "vendas.criar", "vendas.editar", "vendas.finalizar", "vendas.cancelar",
            "financeiro.ver", "financeiro.receber", "financeiro.estornar", "financeiro.formas",
        });

        return new[] { admin, atendimento, soOSeu, financeiro };
    }

    /// <summary>Segunda a sexta 08-18 com pausa, sábado 09-13, domingo fechado.</summary>
    public static IReadOnlyList<HorarioFuncionamento> Funcionamento()
    {
        var semana = new List<HorarioFuncionamento>();
        for (var dia = DayOfWeek.Sunday; dia <= DayOfWeek.Saturday; dia++)
        {
            var util = dia is >= DayOfWeek.Monday and <= DayOfWeek.Friday;
            semana.Add(new HorarioFuncionamento
            {
                DiaDaSemana = dia,
                Aberto = dia != DayOfWeek.Sunday,
                Abertura = dia == DayOfWeek.Sunday ? null : new TimeOnly(util ? 8 : 9, 0),
                Fechamento = dia == DayOfWeek.Sunday ? null : new TimeOnly(util ? 18 : 13, 0),
                PausaInicio = util ? new TimeOnly(12, 0) : null,
                PausaFim = util ? new TimeOnly(13, 0) : null,
                IntervaloSlotMinutos = 30,
            });
        }

        return semana;
    }

    /// <summary>
    /// Sem taxa nenhuma: a da maquininha é a do contrato de cada empresa, e um percentual de
    /// exemplo faria o valor líquido sair errado sem ninguém perceber.
    /// </summary>
    public static IReadOnlyList<FormaPagamento> FormasDePagamento() => new[]
    {
        new FormaPagamento { Nome = "Dinheiro", Codigo = "DINHEIRO" },
        new FormaPagamento { Nome = "PIX", Codigo = "PIX" },
        new FormaPagamento { Nome = "Cartão de débito", Codigo = "DEBITO" },
        new FormaPagamento
        {
            Nome = "Cartão de crédito", Codigo = "CREDITO", PermiteParcelamento = true, MaximoParcelas = 12,
        },
    };

    /// <summary>Aplica as permissões já normalizadas pelo catálogo.</summary>
    private static void AtribuirPermissoes(Perfil perfil, IEnumerable<string> permissoes)
    {
        foreach (var permissao in Permissoes.ComTelasImplicadas(Permissoes.Sanitizar(permissoes)))
        {
            perfil.Permissoes.Add(new PerfilPermissao { Permissao = permissao });
        }
    }
}

/// <summary>
/// As horas de um dia em que a empresa abre. É a jornada de quem trabalha o dia inteiro dela, e
/// a de todos enquanto o plano não traz a jornada por pessoa: a agenda só oferece hora em que
/// alguém trabalha, e nesse plano não há tela onde dizer que alguém trabalha.
/// </summary>
public sealed record Expediente(TimeOnly Inicio, TimeOnly Fim, TimeOnly? PausaInicio, TimeOnly? PausaFim)
{
    /// <summary>
    /// Nulo quando ela não abre. Nesse dia ninguém tem jornada, e é assim que um domingo aberto
    /// por exceção vale para quem atende.
    /// </summary>
    public static Expediente? De(HorarioFuncionamento dia) =>
        dia is { Aberto: true, Abertura: { } inicio, Fechamento: { } fim }
            ? new Expediente(inicio, fim, dia.PausaInicio, dia.PausaFim)
            : null;

    public void AplicarEm(HorarioStaff jornada)
    {
        ArgumentNullException.ThrowIfNull(jornada);
        jornada.Trabalha = true;
        jornada.TurnoId = null;
        (jornada.Inicio, jornada.Fim) = (Inicio, Fim);
        (jornada.PausaInicio, jornada.PausaFim) = (PausaInicio, PausaFim);
    }

    /// <summary>
    /// A pessoa trabalhava exatamente isto? Folga, turno ou hora própria foram escolha de
    /// alguém, num plano que as permite.
    /// </summary>
    public bool EhODe(HorarioStaff? jornada) =>
        jornada is { Trabalha: true, TurnoId: null } && jornada.Inicio == Inicio && jornada.Fim == Fim
        && (jornada.PausaInicio is null || (jornada.PausaInicio, jornada.PausaFim) == (PausaInicio, PausaFim));
}
