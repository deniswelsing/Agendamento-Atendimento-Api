using AgendamentoAtendimento.Api.Jobs;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Serialization;
using AgendamentoAtendimento.Api.Autenticacao;
using AgendamentoAtendimento.Api.Comum;
using AgendamentoAtendimento.Infrastructure.Persistencia;
using AgendamentoAtendimento.Infrastructure.Persistencia.Seed;
using AgendamentoAtendimento.Infrastructure.Servicos;
using AgendamentoAtendimento.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

// ------------------------------------------------------------------ persistência
var conexao = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres não configurada.");

builder.Services.AddDbContext<AppDbContext>(opcoes =>
    opcoes.UseNpgsql(conexao, npgsql => npgsql.MigrationsAssembly(
            typeof(AppDbContext).Assembly.FullName))
        // Tabelas e colunas em snake_case, como manda o costume em PostgreSQL.
        .UseSnakeCaseNamingConvention());

// O contexto é por requisição: quem é o tenant, o usuário e o produto que está chamando.
builder.Services.AddScoped<ContextoAtual>();
builder.Services.AddScoped<IContextoAtual>(sp => sp.GetRequiredService<ContextoAtual>());

// O relógio da empresa: "hoje" e o horário de funcionamento no fuso do tenant. O
// TimeProvider é a fonte do "agora", e é por ele que um teste congela o tempo.
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<RelogioDoTenant>();

builder.Services.AddScoped<DisponibilidadeService>();
builder.Services.AddScoped<AssinaturaService>();
builder.Services.AddScoped<CadastroDeEmpresaService>();
builder.Services.AddSingleton<ConfiguracaoDoPaddle>();
builder.Services.AddHttpClient<ClientePaddle>();
builder.Services.AddScoped<ComprasNoPaddle>();
// O retrato da assinatura por tenant, para a checagem que roda em toda requisição.
builder.Services.AddSingleton<CacheDeAssinatura>();
// O retrato do acesso de cada usuário (ativo e permissões), para a conferência por requisição.
builder.Services.AddSingleton<CacheDeAcesso>();
builder.Services.AddScoped<VendaService>();
builder.Services.AddScoped<CobrancaService>();
builder.Services.AddScoped<PaginaPublicaService>();
builder.Services.AddScoped<LembreteService>();
builder.Services.AddScoped<ListaDeEsperaService>();
builder.Services.AddScoped<PacoteAgendaService>();
builder.Services.AddScoped<RecorrenciaDePacotesService>();
// A varredura diária dos pacotes: avisa o que vence e vira o ciclo do que venceu.
builder.Services.AddHostedService<JobDiarioDePacotes>();
// De minuto em minuto: os lembretes que venceram saem, e a cobrança largada no meio expira.
builder.Services.AddHostedService<JobDeRotina>();
// O canal real (SMTP, provedor) é escolha de quem hospeda. Sem um configurado, o aviso
// vai para o log — e a fila diz isso, em vez de a tela garantir um e-mail que não saiu.
builder.Services.AddScoped<IEnviadorDeLembrete, EnviadorDeLembreteEmLog>();
builder.Services.AddScoped<ServicoDeToken>();

// ------------------------------------------------------------------ autenticação
builder.Services.Configure<OpcoesJwt>(builder.Configuration.GetSection(OpcoesJwt.Secao));
var opcoesJwt = builder.Configuration.GetSection(OpcoesJwt.Secao).Get<OpcoesJwt>() ?? new OpcoesJwt();

if (string.IsNullOrWhiteSpace(opcoesJwt.Chave) || opcoesJwt.Chave.Length < 32)
{
    if (builder.Environment.IsDevelopment())
    {
        opcoesJwt.Chave = "chave-de-desenvolvimento-nao-usar-em-producao-0001";
        builder.Services.PostConfigure<OpcoesJwt>(o => o.Chave = opcoesJwt.Chave);
    }
    else
    {
        throw new InvalidOperationException(
            "Jwt:Chave precisa ter ao menos 32 caracteres fora de desenvolvimento.");
    }
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(opcoes =>
    {
        opcoes.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = opcoesJwt.Emissor,
            ValidAudience = opcoesJwt.Audiencia,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(opcoesJwt.Chave)),
            ClockSkew = TimeSpan.FromSeconds(30),
        };
    });

builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissaoPolicyProvider>();
builder.Services.AddSingleton<IAuthorizationHandler, PermissaoHandler>();
builder.Services.AddAuthorization();

// ------------------------------------------------------------------------- mvc
builder.Services
    .AddControllers()
    .AddJsonOptions(opcoes =>
    {
        opcoes.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        // Enums viajam como texto: o app lê "EMPRESA", não 2.
        opcoes.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        // Hora com ou sem segundos: "09:00" é o que um campo de hora produz.
        opcoes.JsonSerializerOptions.Converters.Add(new HoraFlexivelConverter());
    })
    .ConfigureApiBehaviorOptions(opcoes =>
    {
        // Pedido que nem chega a virar objeto (um número vazio, "45.5" num campo inteiro)
        // volta no formato de todo erro da Api, com os campos que falharam. O ProblemDetails
        // padrão não tem `message`, e as telas mostravam só "Não foi possível concluir".
        opcoes.InvalidModelStateResponseFactory = contexto =>
        {
            var campos = contexto.ModelState
                .Where(e => e.Value?.Errors.Count > 0)
                .Select(e => e.Key.TrimStart('$', '.'))
                .Where(c => c.Length > 0)
                .Distinct()
                .ToList();
            var mensagem = campos.Count == 0
                ? "O pedido veio num formato que a Api não entende."
                : $"Confira {(campos.Count == 1 ? "o campo" : "os campos")}: {string.Join(", ", campos)}.";
            return new BadRequestObjectResult(new ErroApi(mensagem, "DADOS_INVALIDOS", campos));
        };
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(opcoes =>
{
    opcoes.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Agendamento & Atendimento API",
        Version = "v1",
        Description = "Backend do aplicativo Android. Todo dado e toda permissão saem daqui.",
    });
    opcoes.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        In = ParameterLocation.Header,
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
    });
    opcoes.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme
        {
            Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" },
        }] = Array.Empty<string>(),
    });
});

// Quantas vezes a mesma origem tenta entrar ou marca pela página pública.
builder.Services.AddLimitesDeAcesso(builder.Configuration);

builder.Services.AddCors(opcoes => opcoes.AddDefaultPolicy(politica =>
    politica.AllowAnyHeader().AllowAnyMethod().AllowAnyOrigin()));

builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>();

// JSON comprime muito: a agenda de um mês cai de ~430 KB para ~18 KB. Faz diferença no
// celular em 4G, que é onde o app Android e o painel mais rodam.
builder.Services.AddResponseCompression(opcoes =>
{
    opcoes.EnableForHttps = true;
    opcoes.Providers.Add<BrotliCompressionProvider>();
    opcoes.Providers.Add<GzipCompressionProvider>();
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

var app = builder.Build();

// Antes de tudo: daqui em diante o IP da conexão é o do cliente, e não o do proxy.
app.UseProxyConfiavel(app.Configuration);
app.UseMiddleware<TratamentoDeErroMiddleware>();

// Fora das rotas de autenticação: resposta com token e corpo comprimido juntos abrem a
// porta para ataques do tipo BREACH, e o ganho ali é nenhum.
app.UseWhen(
    http => !http.Request.Path.StartsWithSegments("/api/auth"),
    ramo => ramo.UseResponseCompression());

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors();
// Depois do CORS, para o painel conseguir ler o 429; antes de tudo que custa banco.
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<ContextoMiddleware>();
// Antes da autorização: as permissões que decidem são as de agora, não as do token — e
// quem foi desativado ou removido para aqui, mesmo com um token ainda na validade.
app.UseMiddleware<AcessoAtualMiddleware>();
app.UseAuthorization();
// Depois da autorização: sem token o 401 vem antes; com token, a assinatura precisa
// estar em dia em toda rota que não é de entrar, pagar ou da página pública.
app.UseMiddleware<AssinaturaEmDiaMiddleware>();

app.MapControllers();
app.MapHealthChecks("/health").AllowAnonymous();

// ---------------------------------------------------------- migrations e seed
await using (var escopo = app.Services.CreateAsyncScope())
{
    var db = escopo.ServiceProvider.GetRequiredService<AppDbContext>();
    var contexto = escopo.ServiceProvider.GetRequiredService<ContextoAtual>();

    if (app.Configuration.GetValue("Banco:AplicarMigrationsNoStartup", true))
    {
        await db.Database.MigrateAsync();
    }

    contexto.IgnorarFiltroDeTenant = true;
    await DadosIniciais.GarantirPlanosAsync(db);
    contexto.IgnorarFiltroDeTenant = false;

    if (app.Configuration.GetValue("Banco:SemearDemo", false))
    {
        // A senha vem sempre da configuração. A de desenvolvimento está no repositório, que é
        // público: fora de lá ela não serve, e sem outra a empresa de demonstração não nasce.
        var senha = app.Configuration["Banco:SenhaDemo"];
        if (string.IsNullOrWhiteSpace(senha)
            || (!app.Environment.IsDevelopment() && senha == DadosIniciais.SenhaDeDesenvolvimento))
        {
            app.Logger.LogError(
                "Banco:SemearDemo está ligado, mas falta uma senha própria em Banco:SenhaDemo "
                + "(variável de ambiente Banco__SenhaDemo). Os dados de demonstração não foram criados.");
        }
        else
        {
            await DadosIniciais.GarantirTenantDemoAsync(db, contexto, senha);
        }
    }
}

await app.RunAsync();

/// <summary>Exposto para os testes de integração.</summary>
public partial class Program;
