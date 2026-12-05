namespace NexoraRent.Core.Tenancy;

/// <summary>
/// The named permissions endpoints check (docs/adr/0006-rbac-permissions.md). Code asks for a
/// permission, never for a role. A permission applies within the tenant of the request.
/// </summary>
public static class Permissions
{
    public const string DashboardRead = "dashboard.read";
    public const string CustomersRead = "customers.read";
    public const string MessagesRead = "messages.read";
    public const string MessagesUpdate = "messages.update";
    public const string SettingsRead = "settings.read";
    public const string SettingsManage = "settings.manage";
    public const string FleetRead = "fleet.read";
    public const string FleetManage = "fleet.manage";
    public const string MediaUpload = "media.upload";
    public const string ReservationsRead = "reservations.read";
    public const string ReservationsManage = "reservations.manage";
    public const string DeliveriesRead = "deliveries.read";
    public const string DeliveriesManage = "deliveries.manage";
    public const string PricingRead = "pricing.read";
    public const string PricingManage = "pricing.manage";
    public const string ExpensesRead = "expenses.read";
    public const string ExpensesManage = "expenses.manage";
    public const string MaintenanceRead = "maintenance.read";
    public const string MaintenanceManage = "maintenance.manage";
    public const string LoyaltyRead = "loyalty.read";
    public const string LoyaltyManage = "loyalty.manage";
    public const string NotificationsRead = "notifications.read";
    public const string NotificationsManage = "notifications.manage";
    public const string ReviewsRead = "reviews.read";
    public const string ReviewsModerate = "reviews.moderate";
    public const string BlogRead = "blog.read";
    public const string BlogManage = "blog.manage";
    public const string StaffManage = "staff.manage";

    /// <summary>
    /// Invite an owner, grant or take away the owner role, and change an owner's roles or status
    /// (ADR 17). Owners only, so administrators manage everyone but the owners.
    /// </summary>
    public const string StaffOwnersManage = "staff.owners.manage";

    /// <summary>
    /// Run the team of one's own branches (ADR 23): invite staff limited to those branches, change
    /// their roles, branches and access, but only with roles that grant nothing the manager lacks and
    /// never across the whole company. Branch managers hold it.
    /// </summary>
    public const string StaffBranchManage = "staff.branch.manage";

    /// <summary>
    /// See the drivers of a rental and their licence and identity documents (ADR 12). Owners and
    /// administrators only; never in a read-only support session; every view is audited.
    /// </summary>
    public const string CustomerDocumentsRead = "customers.documents.read";

    /// <summary>Record, change, remove and hold a rental's drivers and their documents (ADR 12).</summary>
    public const string CustomerDocumentsManage = "customers.documents.manage";

    /// <summary>
    /// See the platform's support sessions on the company (ADR 9): who looked, why and when. Owners
    /// and administrators only, never a support session itself; not a <c>.read</c> permission, so
    /// roles that read the whole admin area do not get it.
    /// </summary>
    public const string SupportSessionsView = "support_sessions.view";

    /// <summary>
    /// See the company's MultiRent plan, invoices and card; save a card, cancel and resume (ADR 21).
    /// Owners only: the company's money is not an administrator's to commit.
    /// </summary>
    public const string BillingManage = "billing.manage";

    /// <summary>
    /// See the company's MultiRent plan, next charge and invoices with their PDFs, never the card
    /// (ADR 24). Owners and administrators. Not a <c>.read</c> permission, so roles that read the
    /// whole admin area, and read-only support sessions, do not get it.
    /// </summary>
    public const string BillingView = "billing.view";

    /// <summary>Every permission, for checks that the role table only names real ones.</summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        DashboardRead, CustomersRead, MessagesRead, MessagesUpdate, SettingsRead, SettingsManage,
        FleetRead, FleetManage, MediaUpload, ReservationsRead, ReservationsManage, DeliveriesRead,
        DeliveriesManage, PricingRead, PricingManage, ExpensesRead, ExpensesManage, MaintenanceRead,
        MaintenanceManage, LoyaltyRead, LoyaltyManage, NotificationsRead, NotificationsManage,
        ReviewsRead, ReviewsModerate, BlogRead, BlogManage, StaffManage, StaffOwnersManage, StaffBranchManage, SupportSessionsView,
        CustomerDocumentsRead, CustomerDocumentsManage, BillingManage, BillingView,
    };
}

/// <summary>What each standard role grants (docs/adr/0006-rbac-permissions.md).</summary>
public static class RolePermissions
{
    private static readonly string[] Reads =
    [
        Permissions.DashboardRead, Permissions.CustomersRead, Permissions.MessagesRead, Permissions.SettingsRead,
        Permissions.FleetRead, Permissions.ReservationsRead, Permissions.DeliveriesRead, Permissions.PricingRead,
        Permissions.ExpensesRead, Permissions.MaintenanceRead, Permissions.LoyaltyRead, Permissions.NotificationsRead,
        Permissions.ReviewsRead, Permissions.BlogRead,
    ];

    private static readonly Dictionary<string, IReadOnlySet<string>> ByRole = new(StringComparer.Ordinal)
    {
        [TenantRoles.Owner] = Set(Permissions.All),
        [TenantRoles.Administrator] = Set(Permissions.All.Except([Permissions.StaffOwnersManage, Permissions.BillingManage])),

        // Exactly what users.role = 'staff' could do before roles moved to memberships: read the
        // whole admin area, and run reservations, deliveries and the message inbox.
        [TenantRoles.LegacyOperationsStaff] = Set(
            [.. Reads, Permissions.ReservationsManage, Permissions.DeliveriesManage, Permissions.MessagesUpdate]),

        [TenantRoles.BranchManager] = Set(
            [.. Reads, Permissions.ReservationsManage, Permissions.DeliveriesManage, Permissions.MessagesUpdate,
             Permissions.FleetManage, Permissions.MediaUpload, Permissions.MaintenanceManage, Permissions.ExpensesManage,
             Permissions.StaffBranchManage]),
        [TenantRoles.OperationsManager] = Set(
            [.. Reads, Permissions.ReservationsManage, Permissions.DeliveriesManage, Permissions.MessagesUpdate,
             Permissions.MaintenanceManage]),
        [TenantRoles.ReservationAgent] = Set(
            [Permissions.DashboardRead, Permissions.CustomersRead, Permissions.MessagesRead, Permissions.MessagesUpdate,
             Permissions.FleetRead, Permissions.ReservationsRead, Permissions.ReservationsManage, Permissions.PricingRead,
             Permissions.DeliveriesRead, Permissions.LoyaltyRead]),
        [TenantRoles.FleetManager] = Set(
            [Permissions.DashboardRead, Permissions.FleetRead, Permissions.FleetManage, Permissions.MediaUpload,
             Permissions.MaintenanceRead, Permissions.MaintenanceManage, Permissions.ExpensesRead, Permissions.ReservationsRead]),
        [TenantRoles.FleetTechnician] = Set(
            [Permissions.FleetRead, Permissions.MaintenanceRead, Permissions.MaintenanceManage]),
        [TenantRoles.FinanceManager] = Set(
            [Permissions.DashboardRead, Permissions.ReservationsRead, Permissions.ExpensesRead, Permissions.ExpensesManage,
             Permissions.PricingRead, Permissions.PricingManage, Permissions.LoyaltyRead, Permissions.LoyaltyManage,
             Permissions.CustomersRead, Permissions.FleetRead]),
        [TenantRoles.Accountant] = Set(
            [Permissions.DashboardRead, Permissions.ReservationsRead, Permissions.ExpensesRead, Permissions.PricingRead]),
        [TenantRoles.MarketingManager] = Set(
            [Permissions.DashboardRead, Permissions.BlogRead, Permissions.BlogManage, Permissions.MediaUpload,
             Permissions.ReviewsRead, Permissions.ReviewsModerate, Permissions.NotificationsRead, Permissions.NotificationsManage,
             Permissions.LoyaltyRead, Permissions.FleetRead]),
        [TenantRoles.ContentEditor] = Set(
            [Permissions.BlogRead, Permissions.BlogManage, Permissions.MediaUpload, Permissions.FleetRead]),
        [TenantRoles.CustomerSupportAgent] = Set(
            [Permissions.CustomersRead, Permissions.MessagesRead, Permissions.MessagesUpdate, Permissions.ReservationsRead,
             Permissions.ReviewsRead, Permissions.LoyaltyRead, Permissions.FleetRead]),
        [TenantRoles.Auditor] = Set(Reads),

        // Drivers use the delivery app, not the admin area; they are eligible for assignments only.
        [TenantRoles.DeliveryDriver] = Set([]),
    };

    /// <summary>The standard role keys.</summary>
    public static IEnumerable<string> Roles => ByRole.Keys;

    /// <summary>The union of what <paramref name="roleKeys"/> grant; an unknown key grants nothing.</summary>
    public static IReadOnlySet<string> For(IEnumerable<string> roleKeys)
    {
        ArgumentNullException.ThrowIfNull(roleKeys);
        var granted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in roleKeys)
        {
            if (ByRole.TryGetValue(role, out var permissions))
            {
                granted.UnionWith(permissions);
            }
        }

        return granted;
    }

    private static HashSet<string> Set(IEnumerable<string> permissions) => new(permissions, StringComparer.Ordinal);
}
