using Hangfire;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using shrimpcast.Data.Context;
using shrimpcast.Data.Repositories;
using shrimpcast.Data.Repositories.Interfaces;
using shrimpcast.Data.Services;
using shrimpcast.Data.Services.Interfaces;
using shrimpcast.Entities;
using shrimpcast.Hubs;
using shrimpcast.Hubs.Dictionaries;
using shrimpcast.Hubs.Filters;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSystemd();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders =
        ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});
builder.WebHost.ConfigureKestrel(serverOptions =>
{
    serverOptions.ConfigureEndpointDefaults(listenOptions =>
    {
    });
});
builder.Logging.ClearProviders();
builder.Logging.AddConsole();

// Add services to the container.
builder.Services.AddControllersWithViews();
builder.Services.AddDbContext<APPContext>(options =>
  options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

builder.Services.AddDatabaseDeveloperPageExceptionFilter();
builder.Services.AddSignalR(hubOptions =>
{
    hubOptions.EnableDetailedErrors = true;
    hubOptions.MaximumParallelInvocationsPerClient = 2;
    hubOptions.AddFilter<RateLimiting>();
});

builder.Services.AddSingleton(typeof(Connections<>));
builder.Services.AddSingleton(typeof(Pings<>));
builder.Services.AddSingleton(typeof(BingoSuggestions<>));
builder.Services.AddSingleton(typeof(Processes<>));
builder.Services.AddSingleton(typeof(MediaServerLogs<>));
builder.Services.AddSingleton(typeof(LBMetrics<>));
builder.Services.AddSingleton(typeof(ConfigurationSingleton));
builder.Services.AddSingleton(typeof(RateLimits<>));

builder.Services.AddScoped<IConfigurationRepository, ConfigurationRepository>();
builder.Services.AddScoped<ISessionRepository, SessionRepository>();
builder.Services.AddScoped<IMessageRepository, MessageRepository>();
builder.Services.AddScoped<IBanRepository, BanRepository>();
builder.Services.AddScoped<IPollRepository, PollRepository>();
builder.Services.AddScoped<INameColourRepository, NameColourRepository>();
builder.Services.AddScoped<ITorExitNodeRepository, TorExitNodeRepository>();
builder.Services.AddScoped<IVpnAddressRepository, VpnAddressRepository>();
builder.Services.AddScoped<IOBSCommandsRepository, OBSCommandsRepository>();
builder.Services.AddScoped<IAutoModFilterRepository, AutoModFilterRepository>();
builder.Services.AddScoped<INotificationRepository, NotificationRepository>();
builder.Services.AddScoped<IEmoteRepository, EmoteRepository>();
builder.Services.AddScoped<IBingoRepository, BingoRepository>();
builder.Services.AddScoped<IBTCServerRepository, BTCServerRepository>();
builder.Services.AddScoped<IStripeRepository, StripeRepository>();
builder.Services.AddScoped<ISourceRepository, SourceRepository>();
builder.Services.AddScoped<IMediaServerStreamRepository, MediaServerStreamRepository>();
builder.Services.AddScoped<IFFMPEGRepository, FFMPEGRepository>();
builder.Services.AddScoped<IRTMPEndpointRepository, RTMPEndpointRepository>();
builder.Services.AddScoped<IReportMetricsService, ReportMetricsService>();
builder.Services.AddScoped<IDatabaseBackupService, DatabaseBackupService>();
builder.Services.AddScoped<ICachedRemoteMediaInfoRepository, CachedRemoteMediaInfoRepository>();

builder.Services.AddHangfire(configuration => configuration
                .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
                .UseSimpleAssemblyNameTypeSerializer()
                .UseRecommendedSerializerSettings());
builder.Services.AddHangfireServer(options =>
{
    options.SchedulePollingInterval = TimeSpan.FromSeconds(3);
});

GlobalConfiguration.Configuration.UseInMemoryStorage();
var app = builder.Build();
app.UseForwardedHeaders();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

// Initialize 
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var context = services.GetRequiredService<APPContext>();
    DBInitialize.Initialize(context);

    var configuration = services.GetRequiredService<ConfigurationSingleton>();
    await configuration.Initialize();

    var processes = services.GetRequiredService<IFFMPEGRepository>();
    processes.Initialize();

    var metrics = services.GetRequiredService<IReportMetricsService>();
    metrics.Initialize();

    var databaseBackupService = services.GetRequiredService<IDatabaseBackupService>();
    databaseBackupService.Initialize();
}

app.UseHttpsRedirection();
app.UseStaticFiles(new StaticFileOptions
{
    ServeUnknownFileTypes = true,
});

app.UseRouting();
app.MapControllerRoute(
    name: "default",
    pattern: "{controller}/{action=Index}/{id?}");

app.UseCors(builder =>
{
    builder
        .AllowAnyOrigin()
        .AllowAnyHeader()
        .WithMethods("GET", "POST");
});

app.MapHub<SiteHub>("/hubs/ws");
app.MapFallbackToFile("index.html");
app.Run();
