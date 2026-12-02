using Microsoft.EntityFrameworkCore;
using WebPrintService;
using WebPrintService.Data;
using WebPrintService.Services;

var builder = WebApplication.CreateBuilder(args);

// Windows Service support. Without it the Service Control Manager starts the
// process, waits for a service-control handler that never registers, and kills
// it after 30s with "Error 1053: the service did not respond in time" — while
// running the same .exe from a console works perfectly. No-op elsewhere, so the
// Pi and macOS builds are unaffected.
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "Web Print Service";
});

// Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new() { Title = "Web Print Service", Version = "v1" });
});
builder.Services.AddControllers();

// SQLite — beside the binaries, not in the working directory. A Windows service
// starts in C:\Windows\System32, so a relative path would put the settings
// database there, and running the same install by hand would silently use a
// different one.
var dbPath = Path.Combine(AppContext.BaseDirectory, "webprintservice.db");
builder.Services.AddDbContext<PrintDbContext>(opt =>
    opt.UseSqlite($"Data Source={dbPath}"));

// Services — register the right print client based on OS, behind a short-lived
// cache of the printer list (see CachedPrintClient for why). The concrete client
// is registered too so the decorator can be handed it.
if (OperatingSystem.IsWindows())
{
    builder.Services.AddSingleton<WindowsPrintClient>();
    builder.Services.AddSingleton<IPrintClient>(sp =>
        new CachedPrintClient(sp.GetRequiredService<WindowsPrintClient>()));
}
else
{
    builder.Services.AddSingleton<CupsClient>();
    builder.Services.AddSingleton<IPrintClient>(sp =>
        new CachedPrintClient(sp.GetRequiredService<CupsClient>()));
}
builder.Services.AddSingleton<RestartSignal>();
builder.Services.AddHostedService<PrintWorker>();
builder.Services.AddHttpClient();

// Logging — suppress EF command logs
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Query", LogLevel.Warning);

var app = builder.Build();

// Auto-migrate and seed
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<PrintDbContext>();
    db.Database.EnsureCreated();

    // Seed default settings if empty
    if (!db.Settings.Any())
    {
        db.Settings.Add(new ServiceSettings
        {
            ServiceId = "default",
            ServerUrl = builder.Configuration["Print:ServerUrl"] ?? "http://localhost:5110",
            SignalRHub = "/scaleHub"
        });
        db.SaveChanges();
    }
}

// Banner
var port = builder.Configuration["Print:Port"] ?? "5230";
app.Urls.Add($"http://*:{port}");

var startLog = app.Services.GetRequiredService<ILogger<Program>>();
var printSystem = OperatingSystem.IsWindows() ? "Windows Print" : "CUPS (Linux/macOS)";
startLog.LogInformation("============================================");
// The real build version, not a fixed string: an operator comparing the banner
// with the release they installed must see the same number.
var version = (System.Reflection.Assembly.GetEntryAssembly()?
    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
    .FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)?
    .InformationalVersion.Split('+')[0] ?? "?";
startLog.LogInformation("  Web Print Service v{Version}", version);
startLog.LogInformation("  Print System: {PrintSystem}", printSystem);
startLog.LogInformation("  Swagger: http://localhost:{Port}/swagger", port);
startLog.LogInformation("============================================");

app.UseSwagger();
app.UseSwaggerUI();
app.MapControllers();

app.Run();
