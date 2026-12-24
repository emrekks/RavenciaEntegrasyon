using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// How iam.tenant_memberships and iam.tenant_invitations read their stored role: a value this version does not know grants the least.
public sealed class MembershipRoleStorageTests
{
    [Theory]
    [InlineData("OWNER", MembershipRole.Owner)]
    [InlineData("ADMINISTRATOR", MembershipRole.Administrator)]
    [InlineData("OPERATIONS", MembershipRole.Operations)]
    [InlineData("ACCOUNTING", MembershipRole.Accounting)]
    [InlineData("READ_ONLY", MembershipRole.ReadOnly)]
    [InlineData("SUPERVISOR", MembershipRole.ReadOnly)]
    [InlineData("owner", MembershipRole.ReadOnly)]
    [InlineData("", MembershipRole.ReadOnly)]
    public void A_stored_role_reads_as_itself_and_an_unknown_one_as_read_only(string stored, MembershipRole expected)
    {
        foreach (var role in RoleProperties()) Assert.Equal(expected, role.GetValueConverter()!.ConvertFromProvider(stored));
    }

    [Fact]
    public void Every_role_is_read_back_as_it_was_written()
    {
        foreach (var role in RoleProperties())
            foreach (var value in Enum.GetValues<MembershipRole>())
                Assert.Equal(value, role.GetValueConverter()!.ConvertFromProvider(role.GetValueConverter()!.ConvertToProvider(value)));
    }

    private static IProperty[] RoleProperties()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=127.0.0.1;Database=never-opened").Options);
        return [.. new[] { typeof(TenantMembership), typeof(TenantInvitation) }.Select(type => db.Model.FindEntityType(type)!.FindProperty(nameof(TenantMembership.Role))!)];
    }
}
