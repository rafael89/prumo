using Microsoft.Extensions.Options;
using Prumo.Worker;
using Microsoft.EntityFrameworkCore;
using Prumo.Application.Abstractions;
using Prumo.Application.Documents;
using Prumo.Application.Intelligence;
using Prumo.Application.Contributions;
using Prumo.Application.PortfolioImports;
using Prumo.Infrastructure.Ai;
using Prumo.Infrastructure.DocumentSources;
using Prumo.Infrastructure.Documents;
using Prumo.Infrastructure.Persistence;
using Prumo.Infrastructure.Storage;
using Prumo.Infrastructure.Jobs;
using Prumo.Infrastructure.Notifications;
using Prumo.Infrastructure.MarketData;

IHost host = Host.CreateDefaultBuilder(args)
    .ConfigureLogging((context, logging) =>
    {
        logging.AddProvider(new WorkerFileLoggerProvider(WorkerFileLoggerProvider.ResolveDirectory(
            context.Configuration["Storage:RootPath"] ?? "/storage", context.Configuration["Logging:File:Path"])));
        logging.Services.AddSingleton<ILoggerProvider>(sp => new DiscordLogLoggerProvider(sp.GetRequiredService<IDiscordLogNotifier>(), sp.GetRequiredService<IOptions<DiscordOptions>>(), "Worker"));
    })
    .ConfigureServices((context, services) =>
    {
        var aiSettings = context.Configuration.GetSection("AI").Get<AiProviderOptions>() ?? new();
        var aiProvider = aiSettings.Provider.Trim();
        if (string.Equals(aiProvider, "None", StringComparison.OrdinalIgnoreCase))
        {
            // Analysis jobs remain queued until an AI provider is configured.
        }
        else if (string.Equals(aiProvider, "Fake", StringComparison.OrdinalIgnoreCase))
        {
            if (context.HostingEnvironment.IsProduction())
            {
                throw new InvalidOperationException("AI:Provider=Fake não é permitido em Production.");
            }

            services.AddScoped<IAiAnalysisService, FakeAiAnalysisService>();
        }
        else if (string.Equals(aiProvider, "OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            services.AddHttpClient<OpenAiAnalysisService>();
            services.AddScoped<IAiAnalysisService>(provider => new RateLimitedAiAnalysisService(
                provider.GetRequiredService<OpenAiAnalysisService>(),
                provider.GetRequiredService<IAiRequestRateLimiter>(),
                provider.GetRequiredService<ILogger<RateLimitedAiAnalysisService>>()));
        }
        else if (string.Equals(aiProvider, "Gemini", StringComparison.OrdinalIgnoreCase))
        {
            services.AddHttpClient<GeminiAnalysisService>();
            services.AddScoped<IAiAnalysisService>(provider => new RateLimitedAiAnalysisService(
                provider.GetRequiredService<GeminiAnalysisService>(),
                provider.GetRequiredService<IAiRequestRateLimiter>(),
                provider.GetRequiredService<ILogger<RateLimitedAiAnalysisService>>()));
        }
        else
        {
            services.AddHttpClient<HttpAiAnalysisService>();
            services.AddScoped<IAiAnalysisService>(provider => new RateLimitedAiAnalysisService(
                provider.GetRequiredService<HttpAiAnalysisService>(),
                provider.GetRequiredService<IAiRequestRateLimiter>(),
                provider.GetRequiredService<ILogger<RateLimitedAiAnalysisService>>()));
        }

        services.Configure<DiscordOptions>(context.Configuration.GetSection("Discord"));
        services.AddHttpClient("DiscordWebhook");
        services.AddSingleton<DiscordLogNotificationService>();
        services.AddSingleton<IDiscordLogNotifier>(sp => sp.GetRequiredService<DiscordLogNotificationService>());
        services.AddHostedService(sp => sp.GetRequiredService<DiscordLogNotificationService>());
        services.AddDbContext<PrumoDbContext>(options => options.UseNpgsql(context.Configuration.GetConnectionString("Postgres"), npgsql => npgsql.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));
        services.AddScoped<MarketDataService>();
        services.AddScoped<ExternalAssetMaterializer>();
        services.AddScoped<IProcessingJobQueue, PostgresProcessingJobQueue>();
        services.Configure<CvmFnetOptions>(context.Configuration.GetSection("Documents"));
        services.Configure<DocumentDiscoveryOptions>(context.Configuration.GetSection("DocumentDiscovery"));
        services.Configure<DocumentRetentionOptions>(context.Configuration.GetSection("DocumentRetention"));
        services.AddHttpClient<CvmFnetDocumentSource>();
        services.AddHttpClient<CvmFiiMonthlyStructuredSource>();
        services.AddHttpClient<CvmFiiCnpjEnrichmentService>();
        services.AddScoped<CvmFiiMonthlyIngestionService>();
        services.AddScoped<CvmFiiCnpjEnrichmentService>();
        services.Configure<CvmFiiIngestionOptions>(context.Configuration.GetSection("CvmFiiIngestion"));
        services.AddHttpClient("documents", client => client.Timeout = TimeSpan.FromSeconds(180));
        services.Configure<JobProcessingOptions>(context.Configuration.GetSection("Jobs"));
        services.AddSingleton<IValidateOptions<AiProviderOptions>, AiProviderOptionsValidator>();
        services.AddOptions<AiProviderOptions>().Bind(context.Configuration.GetSection("AI")).ValidateOnStart();
        if (aiSettings.Provider.Equals("Gemini", StringComparison.OrdinalIgnoreCase))
        {
            services.AddHttpClient<GeminiContributionIntelligenceProvider>();
            services.AddScoped<IContributionIntelligenceProvider>(provider => provider.GetRequiredService<GeminiContributionIntelligenceProvider>());
        }
        else if (aiSettings.Provider.Equals("Http", StringComparison.OrdinalIgnoreCase))
        {
            services.AddHttpClient<HttpContributionIntelligenceProvider>();
            services.AddScoped<IContributionIntelligenceProvider>(provider => provider.GetRequiredService<HttpContributionIntelligenceProvider>());
        }
        else
        {
            services.AddScoped<IContributionIntelligenceProvider, DeterministicContributionIntelligenceProvider>();
        }
        services.AddSingleton<IAiRequestRateLimiter, AiRequestRateLimiter>();
        services.Configure<TextQualityOptions>(context.Configuration.GetSection("TextQuality"));
        services.AddScoped<HistoricalMaterialityReconciliationService>();
        services.AddSingleton<WorkerMetrics>();
        services.AddSingleton<AiAnalysisValidator>();
        services.AddSingleton<IPortfolioImpactAssessmentService, PortfolioImpactAssessmentService>();
        services.AddSingleton<IPdfOcr, TesseractPdfOcr>();
        services.AddSingleton<IPdfTextExtractor, PdfPigTextExtractor>();
        services.AddSingleton<ITextQualityValidator>(provider => new TextQualityValidator(provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<TextQualityOptions>>().Value));
        services.AddScoped<IDocumentSource>(provider => provider.GetRequiredService<CvmFnetDocumentSource>());
        services.AddScoped<DocumentDiscoveryService>();
        services.AddSingleton<IFileStorage>(_ => new LocalFileStorage(context.Configuration["Storage:RootPath"] ?? "/storage"));
        services.AddHostedService<DocumentDiscoveryWorker>();
        services.AddHostedService<CvmFiiMonthlyIngestionWorker>();
        services.AddHostedService<DocumentStorageRepairWorker>();
        services.AddHostedService<StorageMaintenanceWorker>();
        services.AddSingleton<DocumentDownloadWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<DocumentDownloadWorker>());
        services.AddHostedService<TradingAlertReconciliationWorker>();
        if (!string.Equals(aiProvider, "None", StringComparison.OrdinalIgnoreCase))
        {
            services.AddScoped<DocumentAnalysisProcessor>();
            services.AddHostedService<DocumentAnalysisWorker>();
        }
        services.AddHostedService<ContributionGuidanceWorker>();
    })
    .Build();

var configuredAi = host.Services.GetRequiredService<IOptions<AiProviderOptions>>().Value;
host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AiConfiguration").LogInformation(
    "Provider de IA configurado: {Provider}", configuredAi.Provider);
await host.RunAsync();
