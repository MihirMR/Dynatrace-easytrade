using EasyTrade.BrokerService.Entities.Alerts.Controllers;
using EasyTrade.BrokerService.Entities.Alerts.Repository;
using EasyTrade.BrokerService.Entities.Alerts.Scheduler;
using EasyTrade.BrokerService.Entities.Alerts.Service;
using EasyTrade.BrokerService.Entities.Balances.Repository;
using EasyTrade.BrokerService.Entities.Balances.Service;
using EasyTrade.BrokerService.Entities.Instruments.Repository;
using EasyTrade.BrokerService.Entities.Instruments.Service;
using EasyTrade.BrokerService.Entities.Portfolio.Service;
using EasyTrade.BrokerService.Entities.Prices.ServiceConnector;
using EasyTrade.BrokerService.Entities.Products.Repository;
using EasyTrade.BrokerService.Entities.Trades.Notification;
using EasyTrade.BrokerService.Entities.Trades.Repository;
using EasyTrade.BrokerService.Entities.Trades.Scheduler;
using EasyTrade.BrokerService.Entities.Trades.Service;
using EasyTrade.BrokerService.Helpers.FeatureFlags;
using EasyTrade.BrokerService.Helpers.Metrics;
using EasyTrade.BrokerService.Middleware.CreditCardValidation;
using EasyTrade.BrokerService.ProblemPatterns.OpenFeature;
using EasyTrade.BrokerService.ProblemPatterns.OpenFeature.Providers;
using EasyTrade.BrokerService.ProblemPatterns.OpenFeature.Providers.FeatureFlagService;
using HostInitActions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OpenFeature;

namespace EasyTrade.BrokerService.Helpers;

// Extension for grouping Dependency Injection for this project
public static class BrokerServiceDependencyExtension
{
    public static IServiceCollection AddBrokerServiceDependencyGroup(
        this IServiceCollection services
    )
    {
        services
            .AddInstrumentDependency()
            .AddBalanceDependency()
            .AddPriceDependency()
            .AddProductDependency()
            .AddTradesDependency()
            .AddPortfolioDependency()
            .AddProblemPatternsDependency()
            .AddPortfolioInsightsDependency()
            .AddMiddlewareDependency();
        return services;
    }

    private static IServiceCollection AddBalanceDependency(this IServiceCollection services) =>
        services
            .AddTransient<IBalanceRepository, BalanceRepository>()
            .AddTransient<IBalanceService, BalanceService>();

    private static IServiceCollection AddInstrumentDependency(this IServiceCollection services) =>
        services
            .AddTransient<IInstrumentRepository, InstrumentRepository>()
            .AddTransient<IInstrumentService, InstrumentService>();

    private static IServiceCollection AddPriceDependency(this IServiceCollection services) =>
        services.AddTransient<IPriceServiceConnector, PriceServiceConnector>();

    private static IServiceCollection AddProductDependency(this IServiceCollection services) =>
        services.AddTransient<IProductRepository, ProductRepository>();

    private static IServiceCollection AddTradesDependency(this IServiceCollection services)
    {
        services
            .AddTransient<ITradeRepository, TradeRepositoryWithDbNotResponding>()
            .AddTransient<ITradeService, TradeService>()
            .AddTransient<ILongTradeService, LongTradeService>()
            .AddTransient<ITradeNotificationService, TradeNotificationService>()
            .AddHostedService<LongTradeSchedulerService>();

        return services;
    }

    private static IServiceCollection AddProblemPatternsDependency(this IServiceCollection services)
    {
        services
            .AddSingleton<IPluginManager, PluginManager>()
            .AddSingleton<FeatureProvider, PluginProvider>()
            .AddSingleton<IFeatureFlagServiceConnector, FeatureFlagServiceConnector>();
        services
            .AddAsyncServiceInitialization()
            .AddInitAction<IPluginManager>(async (service) => await service.InitializeAsync());
        return services;
    }

    private static IServiceCollection AddPortfolioDependency(this IServiceCollection services) =>
        services.AddTransient<IPortfolioService, PortfolioService>();

    private static IServiceCollection AddPortfolioInsightsDependency(
        this IServiceCollection services
    )
    {
        services
            .AddTransient<IAlertRepository, AlertRepository>()
            .AddTransient<IPortfolioInsightsService, PortfolioInsightsService>()
            .AddTransient<IAlertService, AlertService>()
            .AddTransient<IAlertEvaluationService, AlertEvaluationService>()
            .AddTransient<PortfolioInsightsFeatureGate>()
            // Takes the gate's decision while routing, before the problem-pattern middleware.
            .AddSingleton<MatcherPolicy, PortfolioInsightsFeatureMatcherPolicy>()
            .AddSingleton<IPortfolioInsightsFeature, PortfolioInsightsFeature>()
            .AddSingleton<PortfolioInsightsMetrics>()
            // One process-wide cap on the existing-repository reads and price fetches the
            // feature's REST paths leave outstanding.
            .AddSingleton<ExistingCallLimits>()
            .AddHostedService<AlertEvaluationSchedulerService>();
        // The portfolio insights flag read never follows a redirect, so a redirect answer stays a
        // non-200 and the feature stays disabled; every other client keeps the host defaults.
        services
            .AddHttpClient(FeatureFlagServiceConnector.PortfolioInsightsClientName)
            .UseSocketsHttpHandler((handler, _) => handler.AllowAutoRedirect = false);
        // The clock of the AlertRepository.CallTimeout bounds in the insights and alert services;
        // the host registers none.
        services.TryAddSingleton(TimeProvider.System);
        // PATCH and DELETE on /v1/alerts/notifications answer 404, as for any non-GUID id.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<MatcherPolicy, AlertController.NotificationsMatcherPolicy>()
        );
        // The alert request bodies bind strictly and within their byte budget; every other body
        // keeps MVC's own JSON formatter and the application's JSON options.
        services.TryAddEnumerable(
            ServiceDescriptor.Transient<
                IConfigureOptions<MvcOptions>,
                AlertController.AlertBodyInputFormatterSetup
            >()
        );

        return services;
    }

    private static IServiceCollection AddMiddlewareDependency(this IServiceCollection services) =>
        services
            .AddSingleton<IMainframeServiceConnector, MainframeServiceConnector>()
            .AddSingleton<CreditCardValidationMiddleware>();
}
