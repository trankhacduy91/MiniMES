using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MiniMes.MockErp;
using MiniMes.MockErp.RabbitMq;
using MiniMes.MockErp.Store;

// Mock ERP (spec M8 2.5): releases production orders to the MES and books what the MES confirms, over RabbitMQ.
//   docker compose --profile erp up -d
//   dotnet user-secrets set RabbitMq:Password <password> --project src/MiniMes.MockErp   (once)
//   dotnet run --project src/MiniMes.MockErp
var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.Sources.Clear();
builder.Configuration
    .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
    .AddUserSecrets("minimes-mockerp")   // whatever the environment: this is a dev tool
    .AddEnvironmentVariables()           // RabbitMq__Password in Docker / CI
    .AddCommandLine(args);

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
builder.Logging.AddFilter("RabbitMQ", LogLevel.Warning);

var rabbit = builder.Configuration.GetSection("RabbitMq").Get<RabbitMqSettings>() ?? new RabbitMqSettings();
if (string.IsNullOrEmpty(rabbit.Password))
{
    Console.Error.WriteLine("RabbitMq:Password is not set. Run: dotnet user-secrets set RabbitMq:Password <password> --project src/MiniMes.MockErp");
    return 1;
}
// Next to the exe by default, so "dotnet run" from any folder finds the same books.
var dbPath = Path.GetFullPath(builder.Configuration["Database"] ?? Path.Combine(AppContext.BaseDirectory, "mockerp.db"));

builder.Services.AddSingleton(rabbit);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ => ErpStore.ForFile(dbPath));
builder.Services.AddSingleton<RabbitMqBus>();
builder.Services.AddSingleton<IErpPublisher>(sp => sp.GetRequiredService<RabbitMqBus>());
builder.Services.AddSingleton<ErpProcessor>();
builder.Services.AddSingleton<ErpOrders>();
builder.Services.AddSingleton<ErpMessageHandler>();
builder.Services.AddHostedService<ErpInboundService>();
builder.Services.AddHostedService<CommandLoop>();

Console.WriteLine($"Books: {dbPath}");
await builder.Build().RunAsync();
return 0;
