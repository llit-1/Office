using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Office.Server.Security;
using Office.Server.KnowledgeLibrary;
using Office.Server.Stock;
using System.Security.Claims;
using System.Text;

// Windows-1251 и другие "старые" кодовые страницы недоступны в .NET Core без явной регистрации —
// нужны для индексации содержимого legacy .doc/.xls/.rtf в библиотеке знаний. Регистрируем один раз,
// максимально рано, чтобы порядок инициализации статических классов не имел значения.
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

var builder = WebApplication.CreateBuilder(args);
// Пароли и строки подключения живут только здесь: файл в .gitignore, в репозиторий не попадает.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);
var allowedCorsOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>()?
    .Where(origin => !string.IsNullOrWhiteSpace(origin))
    .Select(origin => origin.Trim().TrimEnd('/'))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray()
    ?? ["https://localhost:5173"];

// Add services to the container.
builder.Services.AddControllers();
builder.Services.AddHttpClient();
builder.Services
    .AddHttpClient("DeliveryMenuApi")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        UseProxy = false
    });
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient(WarehouseApiClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<WarehouseApiClient>();
builder.Services.AddSingleton<Office.Server.Reports.ReportFileTickets>();
builder.Services.AddSingleton<Office.Server.Locations.EntityFolderService>();
builder.Services.AddScoped<Office.Server.Reports.FranchiseeReportBuilder>();
builder.Services.AddScoped<Office.Server.Reports.ReportsInitializer>();
builder.Services.AddScoped<Office.Server.Services.GlobalService>();
builder.Services.AddScoped<Office.Server.Orders.LegacyOrderMirror>();
builder.Services.AddDbContext<Office.Server.DbContexts.RK7.Rk7Context>(options =>
    options.UseSqlServer(Office.Server.Reports.ReportConnections.Rk7(builder.Configuration)));
builder.Services.AddDbContext<Office.Server.DbContexts.Reports1C.Reports1CContext>(options =>
{
    // Без строки подключения контекст создаётся, но отчёты 1С отвечают понятной ошибкой вместо падения всего контроллера.
    var reports1C = Office.Server.Reports.ReportConnections.Reports1C(builder.Configuration);
    if (reports1C is null)
    {
        options.UseSqlServer();
    }
    else
    {
        options.UseSqlServer(reports1C);
    }
});

var dataProtectionKeysPath = builder.Configuration["DataProtection:KeysPath"];
if (string.IsNullOrWhiteSpace(dataProtectionKeysPath))
{
    dataProtectionKeysPath = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "DataProtection-Keys");
}
else if (!Path.IsPathRooted(dataProtectionKeysPath))
{
    dataProtectionKeysPath = Path.GetFullPath(dataProtectionKeysPath, builder.Environment.ContentRootPath);
}

Directory.CreateDirectory(dataProtectionKeysPath);
var dataProtection = builder.Services
    .AddDataProtection()
    .SetApplicationName(builder.Configuration["DataProtection:ApplicationName"] ?? "Office.Server")
    .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeysPath));

if (OperatingSystem.IsWindows())
{
    dataProtection.ProtectKeysWithDpapi(protectToLocalMachine: true);
}

// ========== SWAGGER (ИСПРАВЛЕНО) ==========
builder.Services.AddEndpointsApiExplorer(); // ← ДОБАВИТЬ ЭТУ СТРОКУ!
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "Office API",
        Version = "v1",
        Description = "API для приложения Office"
    });
});

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = false;
    options.SaveToken = true;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.ASCII.GetBytes(Office.Server.Global.SecretKey)),
        ValidateIssuer = false,
        ValidateAudience = false,
        ValidateLifetime = true,
        NameClaimType = ClaimTypes.Name,
        RoleClaimType = ClaimTypes.Role,
        ClockSkew = TimeSpan.Zero
    };
    options.Events = new JwtBearerEvents
    {
        OnChallenge = context =>
        {
            context.Response.Headers[AuthConstants.AuthChallengeHeaderName] = "1";
            return Task.CompletedTask;
        }
    };
});

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowConfiguredOrigins",
        policy =>
        {
            policy.WithOrigins(allowedCorsOrigins)
                  .AllowAnyMethod()
                  .AllowAnyHeader()
                  .WithExposedHeaders(AuthConstants.AuthChallengeHeaderName)
                  .AllowCredentials();
        });
});

builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
    options.AddPolicy(KnowledgeLibraryRoles.ReaderPolicy, policy =>
        policy.RequireAssertion(context => KnowledgeLibraryRoles.IsReader(context.User)));
});
builder.Services.AddScoped<AuthTokenService>();
builder.Services.AddSingleton<ClientInfoParser>();
builder.Services.AddScoped<KnowledgeLibrarySchemaInitializer>();
builder.Services.AddScoped<Office.Server.StudyMenu.StudyMenuSchemaInitializer>();
builder.Services.AddScoped<Office.Server.StudyMenu.TildaStudyMenuImporter>();
builder.Services.AddSingleton<Office.Server.StudyMenu.StudyMenuPublicCache>();
builder.Services.AddHttpClient(Office.Server.StudyMenu.TildaStudyMenuImporter.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<Office.Server.Assistant.AssistantSchemaInitializer>();
builder.Services.Configure<Office.Server.Assistant.AssistantOptions>(builder.Configuration.GetSection(Office.Server.Assistant.AssistantOptions.SectionName));
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddScoped<Office.Server.Assistant.AssistantQuota>();
builder.Services.AddScoped<Office.Server.Assistant.AssistantKnowledgeAccess>();
builder.Services.AddScoped<Office.Server.Assistant.IAssistantConnector, Office.Server.Assistant.AssistantKnowledgeTools>();
builder.Services.AddScoped<Office.Server.Assistant.IAssistantConnector, Office.Server.Assistant.Connectors.OrdersConnector>();
builder.Services.AddScoped<Office.Server.Assistant.IAssistantConnector, Office.Server.Assistant.Connectors.TradePointsConnector>();
builder.Services.AddScoped<Office.Server.Assistant.IAssistantConnector, Office.Server.Assistant.Connectors.FranchiseeReportsConnector>();
builder.Services.AddScoped<Office.Server.Assistant.IAssistantConnector, Office.Server.Assistant.Connectors.ReportFilesConnector>();
builder.Services.AddScoped<Office.Server.Assistant.IAssistantConnector, Office.Server.Assistant.Connectors.FileOutputConnector>();
builder.Services.AddScoped<Office.Server.Assistant.AssistantConnectors>();
builder.Services.AddScoped<Office.Server.Assistant.IAssistantModelClient, Office.Server.Assistant.OpenAiCompatibleAssistantClient>();
// Прокси нужен, только если провайдера ИИ заблокируют: тогда его адрес задаётся в Assistant:ProxyUrl.
builder.Services
    .AddHttpClient(Office.Server.Assistant.OpenAiCompatibleAssistantClient.HttpClientName, client =>
        client.Timeout = TimeSpan.FromSeconds(Math.Max(30, builder.Configuration.GetValue<int?>("Assistant:TimeoutSeconds") ?? 300)))
    .ConfigurePrimaryHttpMessageHandler(() =>
    {
        var proxyUrl = builder.Configuration["Assistant:ProxyUrl"];
        return string.IsNullOrWhiteSpace(proxyUrl)
            ? new SocketsHttpHandler()
            : new SocketsHttpHandler { Proxy = new System.Net.WebProxy(proxyUrl), UseProxy = true };
    });
builder.Services.AddScoped<Office.Server.Locations.LocationSchemaInitializer>();
builder.Services.AddScoped<Office.Server.VideoDevices.VideoDeviceHeartbeatSchemaInitializer>();
builder.Services.AddScoped<Office.Server.TablePresets.TablePresetSchemaInitializer>();
builder.Services.AddScoped<DeliveryCashRoleInitializer>();
builder.Services.AddScoped<StockRoleInitializer>();
builder.Services.AddScoped<Office.Server.Calculator.CalculatorRoleInitializer>();
builder.Services.AddScoped<Office.Server.Calculator.CalculatorSessionSchemaInitializer>();
builder.Services.AddScoped<NxRoleInitializer>();
builder.Services.AddScoped<SensorsRoleInitializer>();
builder.Services.AddScoped<FactoryRoleInitializer>();
builder.Services.AddScoped<OrdersRoleInitializer>();
// Сервер Nx отвечает по https с самоподписанным сертификатом — проверку отключаем только для этого клиента.
builder.Services
    .AddHttpClient(Office.Server.Nx.NxRestClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
    });
builder.Services.AddScoped<Office.Server.Nx.NxRestClient>();
builder.Services.AddScoped<Office.Server.Nx.NxUserSyncService>();
builder.Services.AddScoped<KnowledgeLibraryIndexer>();
builder.Services.AddSingleton<KnowledgeLibraryIndexQueue>();
builder.Services.AddSingleton<KnowledgeLibraryFileTickets>();
builder.Services.AddSingleton<Office.Server.VideoDevices.VideoPreviewTickets>();
// Сжатие включается только для API приставок (см. UseWhen ниже): JSON списков музыки сжимается ~в 10 раз.
// Видео и аудио (video/*, audio/*) не входят в сжимаемые типы и отдаются как есть, с поддержкой Range.
builder.Services.AddResponseCompression(options => options.EnableForHttps = true);
builder.Services.AddHostedService<KnowledgeLibraryIndexWorker>();

builder.Services.AddDbContext<Office.Server.DbContexts.RKNETDB.RKNETDBContext>(options =>
{
    options.UseSqlServer(Office.Server.Global.MSSqlConnectionString,
        sqlServerOptionsAction: mssqlOptions =>
        {
            mssqlOptions.EnableRetryOnFailure(maxRetryCount: 10, maxRetryDelay: TimeSpan.FromSeconds(30), errorNumbersToAdd: null);
        });
});

builder.Services.AddDbContext<Office.Server.DbContexts.Calculator.CalculatorDbContext>(options =>
{
    options.UseSqlServer(Office.Server.DbContexts.Calculator.CalculatorDbContext.ConnectionStringFrom(Office.Server.Global.MSSqlConnectionString),
        sqlServerOptionsAction: mssqlOptions =>
        {
            mssqlOptions.EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(5), errorNumbersToAdd: null);
        });
});
builder.Services.AddScoped<Office.Server.Calculator.CalculatorService>();
builder.Services.AddHttpClient(Office.Server.Calculator.HttpCalculatorLogSink.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<Office.Server.Calculator.ICalculatorLogSink, Office.Server.Calculator.HttpCalculatorLogSink>();
builder.Services.AddScoped<Office.Server.Calculator.ICalculatorDeferredJobs, Office.Server.Calculator.SqlAgentDeferredJobs>();

builder.Services.AddDbContext<Office.Server.DbContexts.PowerBi.PowerBiContext>(options =>
{
    options.UseSqlServer(Office.Server.Global.PowerBiMSSqlConnectionString,
        sqlServerOptionsAction: mssqlOptions =>
        {
            mssqlOptions.EnableRetryOnFailure(maxRetryCount: 10, maxRetryDelay: TimeSpan.FromSeconds(30), errorNumbersToAdd: null);
        });
});

var app = builder.Build();

try
{
    await using var locationScope = app.Services.CreateAsyncScope();
    await locationScope.ServiceProvider.GetRequiredService<Office.Server.Locations.LocationSchemaInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Location schema (AltName, requisites) initialization failed.");
}

try
{
    // до первого запроса к OfficeUser: без колонок сессии не читается вся таблица
    await using var calculatorSessionScope = app.Services.CreateAsyncScope();
    await calculatorSessionScope.ServiceProvider.GetRequiredService<Office.Server.Calculator.CalculatorSessionSchemaInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Calculator session columns (OfficeUser) initialization failed.");
}

try
{
    await using var roleScope = app.Services.CreateAsyncScope();
    await roleScope.ServiceProvider.GetRequiredService<DeliveryCashRoleInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Delivery and cash role initialization failed.");
}

try
{
    await using var nxRoleScope = app.Services.CreateAsyncScope();
    await nxRoleScope.ServiceProvider.GetRequiredService<NxRoleInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Nx role initialization failed.");
}

try
{
    await using var sensorsRoleScope = app.Services.CreateAsyncScope();
    await sensorsRoleScope.ServiceProvider.GetRequiredService<SensorsRoleInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Sensors role initialization failed.");
}

try
{
    await using var factoryRoleScope = app.Services.CreateAsyncScope();
    await factoryRoleScope.ServiceProvider.GetRequiredService<FactoryRoleInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Factory role initialization failed.");
}

try
{
    await using var ordersRoleScope = app.Services.CreateAsyncScope();
    await ordersRoleScope.ServiceProvider.GetRequiredService<OrdersRoleInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Orders role initialization failed.");
}

try
{
    await using var stockRoleScope = app.Services.CreateAsyncScope();
    await stockRoleScope.ServiceProvider.GetRequiredService<StockRoleInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Stock role initialization failed.");
}

try
{
    await using var calculatorRoleScope = app.Services.CreateAsyncScope();
    await calculatorRoleScope.ServiceProvider.GetRequiredService<Office.Server.Calculator.CalculatorRoleInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Calculator role initialization failed.");
}

try
{
    await using var heartbeatScope = app.Services.CreateAsyncScope();
    await heartbeatScope.ServiceProvider.GetRequiredService<Office.Server.VideoDevices.VideoDeviceHeartbeatSchemaInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Video device heartbeat table initialization failed.");
}

try
{
    await using var tablePresetScope = app.Services.CreateAsyncScope();
    await tablePresetScope.ServiceProvider.GetRequiredService<Office.Server.TablePresets.TablePresetSchemaInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Table presets table initialization failed.");
}

try
{
    await using var reportsScope = app.Services.CreateAsyncScope();
    await reportsScope.ServiceProvider.GetRequiredService<Office.Server.Reports.ReportsInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Reports schema and role initialization failed.");
}

try
{
    await using var knowledgeScope = app.Services.CreateAsyncScope();
    await knowledgeScope.ServiceProvider.GetRequiredService<KnowledgeLibrarySchemaInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Knowledge library schema initialization failed. The rest of Office will continue to start.");
}

try
{
    await using var assistantScope = app.Services.CreateAsyncScope();
    await assistantScope.ServiceProvider.GetRequiredService<Office.Server.Assistant.AssistantSchemaInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Assistant schema initialization failed. The rest of Office will continue to start.");
}

try
{
    await using var studyMenuScope = app.Services.CreateAsyncScope();
    await studyMenuScope.ServiceProvider.GetRequiredService<Office.Server.StudyMenu.StudyMenuSchemaInitializer>().InitializeAsync();
}
catch (Exception ex)
{
    app.Logger.LogError(ex, "Study menu schema initialization failed. The rest of Office will continue to start.");
}

app.UseCors("AllowConfiguredOrigins");

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    // Swagger ДО static files и fallback!
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "Office API V1");
        options.RoutePrefix = "swagger"; // доступ по /swagger
    });
}

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.UseHttpsRedirection();

// Портал нельзя встроить в чужой сайт, браузер не угадывает тип файлов, полный адрес не уходит в Referer.
var frameAncestors = string.Join(" ", allowedCorsOrigins.Prepend("'self'"));
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers.ContentSecurityPolicy = $"frame-ancestors {Office.Server.ExcelAddin.ExcelAddinHosting.FrameAncestors(context.Request.Path, frameAncestors)}";
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    await next();
});

// The SPA shell and its generated assets must be available before a user has a JWT.
// Otherwise the global fallback authorization policy challenges every JS/CSS request,
// and even the anonymous login page cannot start.
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = Office.Server.ExcelAddin.ExcelAddinHosting.ContentTypes(),
});

app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/" + Office.Server.Controllers.VideoDeviceApiController.RoutePrefix),
    branch => branch.UseResponseCompression());

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.MapFallbackToFile("/index.html").AllowAnonymous();

app.Run();
