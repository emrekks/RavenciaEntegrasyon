using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace MarketplaceHub.Infrastructure.Persistence;

// The iam schema: the ASP.NET Identity tables, tenants, memberships, invitations, sessions and the bootstrap state (AppDbContext.OnModelCreating).
internal static class IdentityModelConfiguration
{
    public static void ConfigureIdentityModels(this ModelBuilder builder)
    {
        builder.Entity<ApplicationUser>().ToTable("users", "iam");
        builder.Entity<ApplicationUser>(entity => { entity.Property(x => x.DisplayName).HasMaxLength(160); entity.Property(x => x.Status).HasMaxLength(24); });
        builder.Entity<IdentityRole<Guid>>().ToTable("roles", "iam");
        builder.Entity<IdentityUserRole<Guid>>().ToTable("user_roles", "iam");
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims", "iam");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins", "iam");
        builder.Entity<IdentityRoleClaim<Guid>>().ToTable("role_claims", "iam");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens", "iam");

        builder.Entity<Tenant>(entity =>
        {
            entity.ToTable("tenants", "iam"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Code).HasMaxLength(64); entity.HasIndex(x => x.Code).IsUnique();
            entity.Property(x => x.DisplayName).HasMaxLength(160); entity.Property(x => x.Timezone).HasMaxLength(64);
            entity.Property(x => x.Status).HasConversion(RecordStatusConverter).HasMaxLength(24); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<WorkspacePackage>().WithMany().HasForeignKey(x => x.PackageId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<WorkspacePackage>(entity =>
        {
            entity.ToTable("packages", "iam"); entity.HasKey(x => x.Id); entity.Ignore(x => x.Limits);
            entity.Property(x => x.Name).HasMaxLength(WorkspacePackageService.NameLength); entity.HasIndex(x => x.Name).IsUnique();
            entity.Property(x => x.FullStockFrequency).HasMaxLength(16);
            entity.Property(x => x.Version).IsConcurrencyToken();
        });
        builder.Entity<WorkspacePackageCadence>(entity =>
        {
            entity.ToTable("package_cadences", "iam"); entity.HasKey(x => new { x.PackageId, x.PlatformCode, x.ResourceType });
            entity.Property(x => x.PlatformCode).HasMaxLength(32); entity.Property(x => x.ResourceType).HasMaxLength(64);
            entity.HasOne<WorkspacePackage>().WithMany().HasForeignKey(x => x.PackageId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<TenantQuota>(entity =>
        {
            entity.ToTable("tenant_quotas", "iam"); entity.HasKey(x => x.TenantId); entity.Ignore(x => x.Overrides);
            entity.HasOne<Tenant>().WithOne().HasForeignKey<TenantQuota>(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<TenantSetting>(entity =>
        {
            entity.ToTable("tenant_settings", "iam"); entity.HasKey(x => new { x.TenantId, x.Key });
            entity.Property(x => x.Key).HasMaxLength(128);
            entity.Property(x => x.ValueJson).HasColumnType("jsonb");
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<TenantMembership>(entity =>
        {
            entity.ToTable("tenant_memberships", "iam"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.UserId }).IsUnique();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            entity.Property(x => x.Role).HasConversion(MembershipRoleConverter).HasMaxLength(24); entity.Property(x => x.Status).HasConversion(RecordStatusConverter).HasMaxLength(24);
            entity.Property(x => x.Version).IsConcurrencyToken();
        });
        builder.Entity<TenantInvitation>(entity =>
        {
            entity.ToTable("tenant_invitations", "iam"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.UserId }).IsUnique();
            entity.HasIndex(x => x.UserId);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(x => x.Role).HasConversion(MembershipRoleConverter).HasMaxLength(24);
            entity.Property(x => x.Email).HasMaxLength(256); entity.Property(x => x.DisplayName).HasMaxLength(160);
        });
        builder.Entity<UserSecurity>(entity =>
        {
            entity.ToTable("user_security", "iam"); entity.HasKey(x => x.UserId);
            entity.Property(x => x.TotpState).HasConversion(TotpStateConverter).HasMaxLength(24); entity.Property(x => x.ProtectedTotpSecret).HasMaxLength(2048); entity.Property(x => x.PendingProtectedTotpSecret).HasMaxLength(2048);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<ApplicationUser>().WithOne().HasForeignKey<UserSecurity>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<PlatformAdministrator>(entity =>
        {
            entity.ToTable("platform_administrators", "iam"); entity.HasKey(x => x.UserId);
            entity.HasOne<ApplicationUser>().WithOne().HasForeignKey<PlatformAdministrator>(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<RecoveryCode>(entity =>
        {
            entity.ToTable("recovery_codes", "iam"); entity.HasKey(x => x.Id);
            entity.Property(x => x.CodeDigest).HasMaxLength(128); entity.HasIndex(x => new { x.UserId, x.CodeDigest }).IsUnique();
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<UserSession>(entity =>
        {
            entity.ToTable("user_sessions", "iam"); entity.HasKey(x => x.Id);
            entity.Property(x => x.State).HasConversion(SessionStateConverter).HasMaxLength(40); entity.Property(x => x.TokenHash).HasMaxLength(128);
            entity.HasIndex(x => x.TokenHash).IsUnique(); entity.HasIndex(x => new { x.UserId, x.State });
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<BootstrapState>(entity =>
        {
            entity.ToTable("bootstrap_state", "iam"); entity.HasKey(x => x.Key); entity.Property(x => x.Key).HasMaxLength(64);
            entity.Property(x => x.ConfigurationFingerprint).HasMaxLength(128); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    // A stored role this version does not know grants the least: it reads as READ_ONLY, never as an owner.
    private static readonly ValueConverter<MembershipRole, string> MembershipRoleConverter = new(
        value => value == MembershipRole.Owner ? "OWNER" : value == MembershipRole.Administrator ? "ADMINISTRATOR" : value == MembershipRole.Operations ? "OPERATIONS" : value == MembershipRole.Accounting ? "ACCOUNTING" : "READ_ONLY",
        value => value == "OWNER" ? MembershipRole.Owner : value == "ADMINISTRATOR" ? MembershipRole.Administrator : value == "OPERATIONS" ? MembershipRole.Operations : value == "ACCOUNTING" ? MembershipRole.Accounting : MembershipRole.ReadOnly);
    private static readonly ValueConverter<RecordStatus, string> RecordStatusConverter = new(
        value => value == RecordStatus.Active ? "ACTIVE" : "DISABLED",
        value => value == "ACTIVE" ? RecordStatus.Active : RecordStatus.Disabled);
    // A stored state this version does not know reads as Enabled: the second factor is asked, never skipped. Without a stored secret
    // the code step says so and takes a recovery code (AuthEndpoints.MfaChallengeAsync).
    private static readonly ValueConverter<TotpState, string> TotpStateConverter = new(
        value => value == TotpState.Disabled ? "DISABLED" : value == TotpState.Pending ? "PENDING" : "ENABLED",
        value => value == "PENDING" ? TotpState.Pending : value == "DISABLED" ? TotpState.Disabled : TotpState.Enabled);
    private static readonly ValueConverter<SessionState, string> SessionStateConverter = new(
        value => value == SessionState.PasswordChangeRequired ? "PASSWORD_CHANGE_REQUIRED" : value == SessionState.MfaChallenge ? "MFA_CHALLENGE" : value == SessionState.Active ? "ACTIVE" : "REVOKED",
        value => value == "PASSWORD_CHANGE_REQUIRED" ? SessionState.PasswordChangeRequired : value == "MFA_CHALLENGE" ? SessionState.MfaChallenge : value == "ACTIVE" ? SessionState.Active : SessionState.Revoked);
}
