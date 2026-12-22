# Agendamento & Atendimento — API

Backend em **.NET 8 + PostgreSQL** do aplicativo Android
[Agendamento-Atendimento-Mobile](https://github.com/deniswelsing/Agendamento-Atendimento-Mobile).

O princípio da arquitetura é simples: **todo dado e toda permissão saem daqui**. O
aplicativo é camada de apresentação — ele desenha o que a API devolve e habilita o que a
API permite. Nenhuma regra de preço, disponibilidade ou visibilidade de tela vive no
cliente.

## Estrutura

```
src/
├── AgendamentoAtendimento.Domain/          entidades e regras puras (sem EF, sem ASP.NET)
│   ├── Assinaturas/PrecificacaoAssinatura  a regra dos US$ 10 por usuário extra
│   └── Usuarios/CatalogoPermissoes         catálogo de telas × ações
├── AgendamentoAtendimento.Infrastructure/  EF Core, PostgreSQL, migrations, serviços
│   ├── Persistencia/AppDbContext           multi-tenant, soft delete e auditoria
│   └── Servicos/DisponibilidadeService     motor de encaixes da agenda
└── AgendamentoAtendimento.Api/             controllers, JWT, autorização por permissão
tests/
└── AgendamentoAtendimento.Tests/           xUnit
```

## Como rodar

```bash
# banco
createdb agendamento   # ou docker run -e POSTGRES_PASSWORD=... postgres:16

# a connection string fica em appsettings.json (ConnectionStrings:Postgres)
dotnet run --project src/AgendamentoAtendimento.Api
```

Em `Development` a API aplica as migrations no start e semeia um tenant de demonstração
(`Banco:SemearDemo`). Fora de `Development`, semear exige uma senha própria em
`Banco__SenhaDemo`; sem ela a API sobe, avisa no log e não cria a demonstração. Swagger em `/swagger`, health check em `/health`.

`PaginaPublica:BaseUrl` é o endereço do painel web: o link da página pública que o dono
compartilha sai como `{BaseUrl}/p/{slug}`. Vazio, a Api usa o próprio host — o que só
serve quando o painel é servido pela mesma origem.

**Atrás de proxy.** O IP do cliente (trilha de auditoria e limites) só sai de
`X-Forwarded-For` quando a conexão vem de um proxy confiável. Por padrão são confiáveis o
próprio servidor e as redes privadas; `Proxy:Confiaveis` troca essa lista por IPs ou faixas
CIDR e `Proxy:Saltos` diz quantos proxies há em fila. Com um proxy fora da lista, ou com
mais proxies do que `Saltos`, todos os clientes aparecem com o mesmo IP e dividem o limite.

**Limites por origem.** Entrar, abrir convite e a página pública respondem 429 quando a
mesma origem passa do limite. Os números ficam em `Limites:*` (zero desliga) e valem por
instância da Api; por conta, as tentativas de senha contam em janelas de 15 minutos.
Em `Development` vêm desligados, para os testes do painel poderem entrar à vontade.

```bash
dotnet test
```

## Migrations

```bash
dotnet tool install --global dotnet-ef --version 8.0.34

dotnet ef migrations add <Nome> \
  --project src/AgendamentoAtendimento.Infrastructure \
  --startup-project src/AgendamentoAtendimento.Api \
  --output-dir Persistencia/Migrations

dotnet ef database update \
  --project src/AgendamentoAtendimento.Infrastructure \
  --startup-project src/AgendamentoAtendimento.Api
```

Migrations existentes:

| Migration | O que faz |
|---|---|
| `Inicial` | 22 tabelas, índices e chaves do modelo inteiro |
| `IndicesUnicosIgnoramExcluidos` | torna os 8 índices únicos parciais (`WHERE excluido = false`), para que um registro excluído logicamente não continue segurando a chave |
| `IndicesPorEmail` | índices por e-mail em minúsculas em `usuarios` e `clientes`, para o login e a página pública |

Em produção, deixe `Banco:AplicarMigrationsNoStartup: false` e rode
`dotnet ef database update` (ou o script gerado por `dotnet ef migrations script`) no
pipeline de deploy.

## Decisões que valem saber

**Multi-tenant por filtro global.** Toda entidade de tenant tem `TenantId` preenchido e
filtrado automaticamente pelo `AppDbContext` a partir do token. Nenhum controller escreve
`Where(x => x.TenantId == ...)` — não dá para esquecer.

**Exclusão lógica.** Entidades de tenant têm `Excluido`; o `DELETE` vira `UPDATE`. Por isso
os índices únicos são parciais: sem isso, um e-mail removido bloquearia o recadastro.

**Auditoria automática.** Toda inserção, alteração e exclusão de entidade de tenant grava
uma linha em `audit_logs` com o que mudou, quem mudou e por qual produto. Campos com
`senha` ou `token` no nome nunca entram na trilha.

**Datas e fuso.** Todo `DateTimeOffset` que a Api grava e devolve é um instante real, em
UTC. Horário de funcionamento, jornadas, "hoje" e os filtros por data (`data`, `de`, `ate`)
são interpretados no fuso da empresa (`Tenant.FusoHorario`, padrão `America/Sao_Paulo`) pelo
`RelogioDoTenant`: o encaixe das 08:00 de São Paulo sai como `11:00:00+00:00`.

**Permissões como catálogo.** `GET /api/perfis/catalogo` devolve as telas e as ações de
cada uma. O admin monta os perfis a partir dessa lista e o app renderiza a tela de
permissões sem conhecer nenhuma chave por conta própria. Uma ação sempre implica a tela
dela, então não existe perfil "cego que edita".

**Assinatura compartilhada com o PetShop.Route.** O cabeçalho `X-Produto` diz qual produto
está chamando; a tabela `assinatura_produtos` diz quais produtos o plano cobre. Os assentos
são contados uma vez só para a suíte, e o mesmo refresh token troca de produto em
`POST /api/auth/refresh`. O app irmão que recebe a sessão pelo ContentProvider chama
`POST /api/auth/sessao-irma` uma vez para ganhar um par de tokens próprio — o refresh roda o
token a cada uso, e dividir um só fazia um app derrubar o outro.

**402 é um código de negócio.** Assinatura inativa, produto não coberto ou time sem assento
livre respondem `402 Payment Required` com o motivo. É por esse status que o app abre a
tela de compra de assento. A assinatura é conferida em **toda** rota autenticada (402
`ASSINATURA_INATIVA`), menos as de entrar, do bootstrap, de pagar e a página pública; e
aumentar assentos pelo `PUT /api/assinatura/assentos` responde 402
`ASSENTOS_EXIGEM_PAGAMENTO` — assento a mais só entra pelo checkout.

## Endpoints

Documentação completa em [`docs/ENDPOINTS.md`](docs/ENDPOINTS.md).

| Área | Rotas |
|---|---|
| Autenticação | `POST /api/auth/{login,refresh,sessao-irma,logout}`, `GET /api/auth/convite/{token}`, `POST /api/auth/convite/aceitar` |
| Bootstrap | `GET /api/bootstrap` — usuário, permissões, telas, time, formas, horários, rótulos |
| Clientes | CRUD em `/api/clientes` |
| Catálogo | CRUD em `/api/catalogo/itens` |
| Agenda | CRUD em `/api/agendamentos` + `/disponibilidade` e `/disponibilidade/periodo` |
| Vendas | CRUD em `/api/vendas` + `/pagamentos`, `/pagamentos/{id}/estorno`, `/finalizar` |
| Financeiro | CRUD em `/api/formas-pagamento` |
| Horários | `/api/horarios/funcionamento`, `/staff` e as exceções de cada um |
| Time | CRUD em `/api/time/membros` + `/membros/{id}/convite` (link de convite) |
| Perfis | CRUD em `/api/perfis` + `/catalogo` |
| Assinatura | `/api/assinatura/{planos,atual,cotacao,assentos}`, Paddle (checkout e webhook) e Google Play |
| Painel | `GET /api/dashboard/resumo` |

## Pendências conhecidas

As chamadas externas dos gateways estão isoladas e **ainda não implementadas**:
`CriarTransacaoPaddleAsync` e `ValidarCompraPlayAsync` em `AssinaturaController` lançam
erro explicando o que falta configurar (a transação do Paddle precisa levar o `custom_data`
de `WebhookPaddle.DadosDaCompra`, que o webhook usa para aplicar os assentos comprados). Todo o resto do fluxo de assinatura (planos,
cotação, assentos, entitlement por produto) está pronto e coberto por testes.
