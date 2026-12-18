using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TradingBot.Data;
using TradingBot.Hubs;
using TradingBot.Models;
using TradingBot.Services;
using TradingBot.Core.Interfaces;

var builder = WebApplication.CreateBuilder(args);

var adminPasswordHash = builder.Configuration["Admin:PasswordHash"];
if (string.IsNullOrWhiteSpace(adminPasswordHash))
{
    const string message =
        "Admin:PasswordHash is required. Generate a BCrypt hash with " +
        "TradingBot.Tools.PasswordHasher.Hash(plaintext), then set it with " +
        "`dotnet user-secrets set \"Admin:PasswordHash\" \"<hash>\"`.";
    Console.Error.WriteLine(message);
    throw new InvalidOperationException(message);
}

// --- 1. DATABASE ---
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection")));

// --- 2. READ CONFIGURATION ---
var tradingMode = builder.Configuration["TradingBot:Mode"] ?? "Paper";
var enableLiveOrders = builder.Configuration.GetValue<bool>("TradingBot:Binance:EnableLiveOrders");
var liveAcknowledgementSource =
    LiveTradingAcknowledgement.FindLocalSource(builder.Configuration);

builder.Services.AddSingleton<IPriceFeed, BinancePriceFeed>();

// --- 2a. STARTUP SAFETY GUARD ---
// Live mode requires an explicit acknowledgement from user-secrets or env.
if (LiveTradingAcknowledgement.MustRefuseStartup(
        tradingMode, liveAcknowledgementSource))
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.WriteLine("==============================================================");
    Console.WriteLine(" REFUSING TO START");
    Console.WriteLine(" Live mode requires an acknowledgement from user-secrets or");
    Console.WriteLine(" the TradingBot__Safety__LiveTradingAcknowledged environment variable.");
    Console.WriteLine("==============================================================");
    Console.ResetColor();
    return; // exit before building the app
}

if (tradingMode.Equals("Live", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine(
        $"Live mode active; acknowledgement source: {liveAcknowledgementSource}.");
    if (enableLiveOrders)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine("==============================================================");
        Console.WriteLine(" !! LIVE TRADING MODE - REAL MONEY AT RISK !!               ");
        Console.WriteLine(" Orders will be sent to Binance with REAL funds.          ");
        Console.WriteLine("==============================================================");
        Console.ResetColor();
    }
}

// --- 3. REGISTER BROKER ---
if (tradingMode.Equals("Live", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IBrokerClient, BinanceBroker>();
    builder.Services.AddScoped<IMarketDataService, MarketDataService>();

    Console.WriteLine("=========================================");
    Console.WriteLine(" BOT STARTED IN LIVE DATA MODE");
    Console.WriteLine(" Real prices from Binance.");
    Console.WriteLine(enableLiveOrders
        ? " LIVE ORDERS ENABLED - real money at risk."
        : " LIVE ORDERS DISABLED - orders will be rejected by broker.");
    Console.WriteLine("=========================================");
}
else
{
    builder.Services.AddSingleton<IBrokerClient, PaperBroker>();
    builder.Services.AddScoped<IMarketDataService, MarketDataService>();

    Console.WriteLine("=========================================");
    Console.WriteLine(" BOT STARTED IN PAPER MODE");
    Console.WriteLine(" No real money at risk.");
    Console.WriteLine("=========================================");
}

// --- 4. OTHER SERVICES ---
builder.Services.AddSingleton<ReconciliationGate>();
builder.Services.AddScoped<ITradingBotService>(serviceProvider =>
    new TradingBotService(
        serviceProvider.GetRequiredService<AppDbContext>(),
        serviceProvider.GetRequiredService<IMarketDataService>(),
        serviceProvider.GetRequiredService<IBrokerClient>(),
        serviceProvider.GetRequiredService<IConfiguration>(),
        serviceProvider.GetRequiredService<ILogger<TradingBotService>>(),
        serviceProvider.GetRequiredService<ISafetyService>(),
        serviceProvider.GetRequiredService<ReconciliationGate>()));
builder.Services.AddScoped<ISignalService, SignalService>();
builder.Services.AddScoped<IBacktestService, BacktestService>();
builder.Services.AddHttpClient();
builder.Services.AddScoped<INewsService, NewsService>(); // Register concrete class for the background worker
builder.Services.AddScoped<NewsService>();
builder.Services.AddHostedService<NewsWorker>();
builder.Services.AddHostedService<RegimeManagerWorker>();
builder.Services.AddHostedService<StopLossMonitorWorker>();
builder.Services.AddHostedService<ReconciliationRetryWorker>();
// Item P7: Daily Trend Hold, paper only (signals + paper ledger, no orders).
builder.Services.AddScoped<DailyTrendHoldService>();
builder.Services.AddHostedService<DailyTrendHoldWorker>();
// ForgeHub Telegram reports: read-only, never places orders. Secrets via user-secrets only.
builder.Services.AddHostedService<TelegramReporterWorker>();

// --- Safety Service (in-memory kill switch) ---
builder.Services.AddSingleton<ISafetyService, SafetyService>();

// --- 5. BACKGROUND SERVICES ---
builder.Services.AddHostedService<LivePriceService>();

// --- 6. SIGNALR ---
builder.Services.AddSignalR();

// --- 7. MVC + ANTIFORGERY ---
builder.Services.AddControllersWithViews(options =>
{
    // Validate antiforgery on every POST by default.
    options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
});

// --- 8. AUTHENTICATION (cookie, single admin user) ---
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Account/Login";
        options.LogoutPath = "/Account/Logout";
        options.AccessDeniedPath = "/Account/Login";
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.SlidingExpiration = true;
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
    });

builder.Services.AddAuthorization();

var app = builder.Build();

// --- 9. DATABASE MIGRATION ---
// Phase 0: keep EnsureCreated for now (migrations come in Phase 2).
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate(); // apply migrations if any
    var tradingService = scope.ServiceProvider
        .GetRequiredService<ITradingBotService>();
    await tradingService.ResolvePendingTradesAsync();
    db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
    var reconciliationGate = app.Services
        .GetRequiredService<ReconciliationGate>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    if (tradingMode.Equals("Live", StringComparison.OrdinalIgnoreCase))
    {
        var broker = scope.ServiceProvider.GetRequiredService<IBrokerClient>();
        await reconciliationGate.RunStartupAsync(
            true,
            () => ExchangePositionImporter.ImportAsync(db, broker, logger),
            logger);
    }
    else
        await reconciliationGate.RunStartupAsync(
            false, () => Task.CompletedTask, logger);
}

// --- 10. PIPELINE ---
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();

app.UseAuthentication();   // <-- REQUIRED for [Authorize] to work
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Dashboard}/{action=Index}/{id?}");

app.MapHub<TradingHub>("/tradingHub");

app.Run();

internal static class LiveTradingAcknowledgement
{
    private const string ConfigurationKey =
        "TradingBot:Safety:LiveTradingAcknowledged";

    internal static string? FindLocalSource(
        Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        if (!bool.TryParse(configuration[ConfigurationKey], out var acknowledged) ||
            !acknowledged || configuration is not Microsoft.Extensions.Configuration.IConfigurationRoot root)
            return null;

        foreach (var provider in root.Providers.Reverse())
        {
            if (!provider.TryGet(ConfigurationKey, out var value))
                continue;
            if (!bool.TryParse(value, out var providerAcknowledged) || !providerAcknowledged)
                return null;

            if (provider is Microsoft.Extensions.Configuration.EnvironmentVariables.EnvironmentVariablesConfigurationProvider)
                return "environment variable";
            if (provider.GetType().FullName ==
                "Microsoft.Extensions.Configuration.UserSecrets.UserSecretsConfigurationProvider")
                return "user-secrets";

            // A higher-priority non-local provider supplied the true value.
            return null;
        }
        return null;
    }

    internal static bool MustRefuseStartup(string mode, string? localSource) =>
        mode.Equals("Live", StringComparison.OrdinalIgnoreCase) &&
        localSource is null;
}
