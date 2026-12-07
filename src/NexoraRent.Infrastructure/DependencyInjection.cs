using Amazon.S3;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NexoraRent.Core.Billing;
using NexoraRent.Core.Email;
using NexoraRent.Core.Blog;
using NexoraRent.Core.Cars;
using NexoraRent.Core.Catalog;
using NexoraRent.Infrastructure.Billing;
using NexoraRent.Infrastructure.Email;
using NexoraRent.Infrastructure.Blog;
using NexoraRent.Infrastructure.Catalog;
using NexoraRent.Core.Reservations;
using NexoraRent.Core.AdminOverview;
using NexoraRent.Core.Deliveries;
using NexoraRent.Core.Drivers;
using NexoraRent.Core.Expenses;
using NexoraRent.Core.Loyalty;
using NexoraRent.Core.Maintenance;
using NexoraRent.Core.Messages;
using NexoraRent.Core.Notifications;
using NexoraRent.Core.Platform;
using NexoraRent.Core.Pricing;
using NexoraRent.Core.Reviews;
using NexoraRent.Core.Settings;
using NexoraRent.Core.Tenancy;
using NexoraRent.Core.Uploads;
using NexoraRent.Core.Users;
using NexoraRent.Infrastructure.Cars;
using NexoraRent.Infrastructure.Platform;
using NexoraRent.Infrastructure.Data;
using NexoraRent.Infrastructure.Reservations;
using NexoraRent.Infrastructure.AdminOverview;
using NexoraRent.Infrastructure.Deliveries;
using NexoraRent.Infrastructure.Drivers;
using NexoraRent.Infrastructure.Expenses;
using NexoraRent.Infrastructure.Loyalty;
using NexoraRent.Infrastructure.Maintenance;
using NexoraRent.Infrastructure.Messages;
using NexoraRent.Infrastructure.Notifications;
using NexoraRent.Infrastructure.Pricing;
using NexoraRent.Infrastructure.Reviews;
using NexoraRent.Infrastructure.Settings;
using NexoraRent.Infrastructure.Tenancy;
using NexoraRent.Infrastructure.Uploads;
using NexoraRent.Infrastructure.Users;

namespace NexoraRent.Infrastructure;

public static class DependencyInjection
{
    private static int _dapperConfigured;

    public static IServiceCollection AddInfrastructure(this IServiceCollection services)
    {
        if (Interlocked.Exchange(ref _dapperConfigured, 1) == 0)
        {
            // Map snake_case columns (price_per_day) to PascalCase properties (PricePerDay).
            DefaultTypeMap.MatchNamesWithUnderscores = true;
            SqlMapper.AddTypeHandler(new JsonStringListHandler());
        }

        services.AddSingleton<MySqlConnectionFactory>();
        services.AddScoped<ICarRepository, CarRepository>();
        services.AddScoped<ICatalogRepository, CatalogRepository>();
        services.AddScoped<IBrandBranchRepository, BrandBranchRepository>();
        services.AddScoped<IBlogRepository, BlogRepository>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<ICustomerAccountRepository, CustomerAccountRepository>();
        services.AddScoped<IRefreshSessionRepository, RefreshSessionRepository>();
        services.AddScoped<IStaffMfaRepository, StaffMfaRepository>();
        services.AddSingleton<IPasswordHasher, BCryptPasswordHasher>();
        services.AddScoped<IReservationRepository, ReservationRepository>();
        services.AddScoped<IBookingHoldRepository, BookingHoldRepository>();
        services.AddScoped<IAdminReservationRepository, AdminReservationRepository>();
        services.AddScoped<IReviewRepository, ReviewRepository>();
        services.AddScoped<IAdminReviewRepository, AdminReviewRepository>();
        services.AddScoped<IPricingRepository, PricingRepository>();
        services.AddScoped<IBrandPriceRepository, BrandPriceRepository>();
        services.AddScoped<IRentalDriverRepository, RentalDriverRepository>();
        services.AddScoped<ILoyaltyRepository, LoyaltyRepository>();
        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<INotificationSender, NotificationSender>();
        services.AddScoped<IExpenseRepository, ExpenseRepository>();
        services.AddScoped<IMaintenanceRepository, MaintenanceRepository>();
        services.AddScoped<IAdminCarRepository, AdminCarRepository>();
        services.AddScoped<IAdminBlogRepository, AdminBlogRepository>();
        services.AddScoped<IDeliveryRepository, DeliveryRepository>();
        services.AddScoped<IAdminOverviewRepository, AdminOverviewRepository>();
        services.AddScoped<IContactMessageRepository, ContactMessageRepository>();
        services.AddScoped<ISettingsRepository, SettingsRepository>();
        services.AddScoped<IStorefrontProfileRepository, StorefrontProfileRepository>();
        services.AddScoped<IMembershipRepository, MembershipRepository>();
        services.AddScoped<ICompanyStaffRepository, CompanyStaffRepository>();
        services.AddScoped<IBillingRepository, BillingRepository>();
        services.AddScoped<IEmailOutbox, EmailOutbox>();
        services.AddScoped<IBranchScopeRepository, BranchScopeRepository>();
        services.AddScoped<IPlatformStaffRepository, PlatformStaffRepository>();
        services.AddScoped<IPlatformStaffAdminRepository, PlatformStaffAdminRepository>();
        services.AddScoped<IPlatformCompanyRepository, PlatformCompanyRepository>();
        services.AddScoped<ISupportSessionRepository, SupportSessionRepository>();
        services.AddScoped<IPlatformAuditRepository, PlatformAuditRepository>();
        services.AddSingleton<IDataTenant, DataTenant>();
        services.AddScoped<IStorefrontRepository, StorefrontRepository>();
        services.TryAddSingleton(TimeProvider.System);

        services.AddSingleton<IImageOptimizer, VipsImageOptimizer>();
        services.AddSingleton<IAmazonS3>(provider => ObjectImageStorage.CreateClient(provider.GetRequiredService<IOptions<ImageStorageOptions>>().Value));
        services.AddSingleton<IImageStorage>(provider =>
            provider.GetRequiredService<IOptions<ImageStorageOptions>>().Value.UseObjectStorage
                ? ActivatorUtilities.CreateInstance<ObjectImageStorage>(provider)
                : ActivatorUtilities.CreateInstance<LocalImageStorage>(provider));
        services.AddSingleton<IDocumentStorage>(provider =>
            provider.GetRequiredService<IOptions<ImageStorageOptions>>().Value.UseObjectStorage
                ? ActivatorUtilities.CreateInstance<ObjectDocumentStorage>(provider)
                : ActivatorUtilities.CreateInstance<LocalDocumentStorage>(provider));
        services.AddScoped<IDocumentScanRepository, DocumentScanRepository>();
        return services;
    }
}
