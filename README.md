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

**Limites por origem.** Entrar, abrir conta, abrir convite e a página pública respondem 429
quando a mesma origem passa do limite. Os números ficam em `Limites:*` (zero desliga) e valem por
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
| `VendaPeloPaddle` | `estado_do_gateway_em` em `assinaturas` (de quando é, no gateway, o estado gravado aqui: é o que faz um aviso atrasado ser reconhecido) e `assinatura_sobrando` em `eventos_gateway` (a que falta cancelar depois de uma compra em dobro) |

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

**A empresa abre a conta sozinha.** `POST /api/auth/cadastro` cria a empresa, os perfis, o
horário de funcionamento, as formas de recebimento e a pessoa que abriu (administradora, e
atendendo), já no plano de entrada. O que nasce está em `EmpresaPadrao`, o mesmo ponto de
partida da demonstração. No plano sem jornada por pessoa, a jornada de quem segue o horário
da empresa acompanha a mudança dele: sem isso, abrir um dia a mais não abriria horário nenhum
na agenda. Folga, turno e hora própria, de quando o plano era maior, ficam como estavam.

## Vender pelo Paddle

Sem estas chaves a Api não cobra ninguém: a vitrine diz que os planos pagos não estão à
venda e o checkout responde `PADDLE_NAO_CONFIGURADO`. Nenhuma delas vai para o repositório,
que é público: use variáveis de ambiente (`Paddle__ApiKey`, `Paddle__Precos__PLATINUM__Mensal`…).

1. **Preços.** No Paddle, em Catalog, crie os preços mensal e anual do Platinum e do Ultimate,
   e um preço mensal e um anual para a pessoa adicional. Os valores são os da tabela de planos
   (a compra é recusada com `PRECO_DIVERGENTE` se não baterem). No da pessoa adicional, suba a
   quantidade máxima, que nasce em 100. Deixe a conversão automática de moeda desligada: a
   tabela é em dólar.

   | Configuração | O que é |
   |---|---|
   | `Paddle:Precos:PLATINUM:Mensal` e `:Anual` | id do preço, `pri_…` |
   | `Paddle:Precos:ULTIMATE:Mensal` e `:Anual` | id do preço, `pri_…` |
   | `Paddle:Precos:PESSOA_ADICIONAL:Mensal` e `:Anual` | cada pessoa além das que o plano inclui |

2. **Chaves.** Em Developer tools, crie a chave da API (`Paddle:ApiKey`, com permissão de
   escrita em transações e assinaturas) e o token do navegador (`Paddle:ClientToken`). O token é
   público; a chave, não.
3. **Página de pagamento.** `Web:BaseUrl` é o endereço do painel, na versão que já tem a
   página `/pagamento`. Em Checkout settings, ponha `{Web:BaseUrl}/pagamento` como link de
   pagamento padrão e peça a aprovação do domínio.
4. **Avisos.** Em Notifications, crie um destino para `{Api}/api/assinatura/paddle/webhook` com
   os eventos `subscription.created`, `subscription.updated` e `transaction.completed`. O
   segredo dele é `Paddle:WebhookSecret`.

Para ensaiar sem cobrar, use uma conta de testes do Paddle: as chaves dela, o token que começa
com `test_` e `Paddle:ApiBase` em `https://sandbox-api.paddle.com`.

## Endpoints

Documentação completa em [`docs/ENDPOINTS.md`](docs/ENDPOINTS.md).

| Área | Rotas |
|---|---|
| Autenticação | `POST /api/auth/{cadastro,login,refresh,sessao-irma,logout}`, `GET /api/auth/convite/{token}`, `POST /api/auth/convite/aceitar` |
| Bootstrap | `GET /api/bootstrap` — usuário, permissões, telas, time, formas, horários, rótulos |
| Clientes | CRUD em `/api/clientes` |
| Catálogo | CRUD em `/api/catalogo/itens` |
| Agenda | CRUD em `/api/agendamentos` + `/disponibilidade` e `/disponibilidade/periodo` |
| Vendas | CRUD em `/api/vendas` + `/pagamentos`, `/pagamentos/{id}/estorno`, `/finalizar` |
| Financeiro | CRUD em `/api/formas-pagamento` |
| Horários | `/api/horarios/funcionamento`, `/staff` e as exceções de cada um |
| Time | CRUD em `/api/time/membros` + `/membros/{id}/convite` (link de convite) |
| Perfis | CRUD em `/api/perfis` + `/catalogo` |
| Assinatura | `/api/assinatura/{vitrine,planos,atual,cotacao,assentos,gratuito}`, Paddle (compra, troca, gerenciar e webhook) e Google Play |
| Painel | `GET /api/dashboard/resumo` |

## Pendências conhecidas

A validação da compra do Google Play **ainda não está implementada**: `ValidarCompraPlayAsync`,
em `AssinaturaController`, responde `PLAY_NAO_IMPLEMENTADO`. A venda pelo Paddle está pronta e
coberta por testes, sem ter sido usada ainda com uma conta de verdade: falta configurá-la como
descrito acima.

Não há envio de e-mail nesta instalação. Quem abre a conta não confirma o endereço, e não
existe recuperação de senha.
