using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgendamentoAtendimento.Infrastructure.Persistencia.Migrations
{
    /// <summary>
    /// Entrar e marcar pela página pública procuram por e-mail sem diferenciar maiúsculas, o
    /// que o índice comum não atende. Índice sobre expressão o EF não descreve: vai em SQL.
    /// </summary>
    public partial class IndicesPorEmail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "CREATE INDEX IF NOT EXISTS ix_usuarios_email_minusculo ON usuarios (lower(email));");
            migrationBuilder.Sql(
                "CREATE INDEX IF NOT EXISTS ix_clientes_tenant_id_email_minusculo ON clientes (tenant_id, lower(email));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS ix_clientes_tenant_id_email_minusculo;");
            migrationBuilder.Sql("DROP INDEX IF EXISTS ix_usuarios_email_minusculo;");
        }
    }
}
