using MarketplaceHub.Domain;

namespace MarketplaceHub.Api.Settings;

// The changes Ayarlar › Kullanıcılar makes to another person's account.
public enum UserManagementAction
{
    ChangeRole,
    Disable,
    Enable,
    ResetPassword,
    ResetMfa,
    RevokeSessions
}

// Who may change whom (IND-003, 7 Dec 2026), decided from the roles alone before anything is counted or written:
//   - only the owner and administrators manage users (the route gate says the same; this repeats it);
//   - nobody changes their own account here (Güvenlik is for that), so nobody demotes, disables or locks out themself;
//   - an owner's account is changed by an owner only, and only an owner gives the owner role;
//   - an administrator's account (its role, state, password, second factor and sessions) is changed by an owner only.
//     Before, an administrator could demote another administrator, then reset the password and second factor that
//     CredentialGuard protected, promote the account back and sign in as it.
// The last active owner is never demoted or disabled (TakesAwayAnOwner, checked against the database under a lock).
internal static class UserManagementPolicy
{
    internal sealed record Refusal(string Code, string Message);

    internal static readonly Refusal NotAManager = new("PERMISSION_DENIED", "Kullanıcıları yalnız sahip ve yöneticiler yönetebilir.");
    internal static readonly Refusal SelfChange = new("SELF_CHANGE_REFUSED", "Kendi hesabınızı buradan değiştiremezsiniz; Güvenlik ayarlarını kullanın.");
    internal static readonly Refusal OwnerProtected = new("OWNER_PROTECTED", "Sahip hesabını yalnız bir sahip değiştirebilir.");
    internal static readonly Refusal AdministratorProtected = new("ADMIN_PROTECTED", "Bir yöneticinin rolünü, durumunu, parolasını, iki adımlı doğrulamasını ve oturumlarını yalnız bir sahip değiştirebilir.");
    internal static readonly Refusal OwnerRoleReserved = new("OWNER_ROLE_RESERVED", "Sahip rolünü yalnız bir sahip verebilir.");

    internal static Refusal? Decide(string? actorRole, bool self, MembershipRole target, UserManagementAction action, MembershipRole? newRole = null)
    {
        var actor = UserManagementEndpoints.ParseRole(actorRole);
        if (actor is not (MembershipRole.Owner or MembershipRole.Administrator)) return NotAManager;
        if (self) return SelfChange;
        var owner = actor == MembershipRole.Owner;
        if (target == MembershipRole.Owner && !owner) return OwnerProtected;
        if (target == MembershipRole.Administrator && !owner) return AdministratorProtected;
        if (action == UserManagementAction.ChangeRole && newRole == MembershipRole.Owner && !owner) return OwnerRoleReserved;
        return null;
    }

    // The change leaves the workspace with one owner fewer: the endpoint then checks that another active owner remains.
    internal static bool TakesAwayAnOwner(UserManagementAction action, MembershipRole target, MembershipRole? newRole) =>
        target == MembershipRole.Owner && (action == UserManagementAction.Disable || action == UserManagementAction.ChangeRole && newRole is { } role && role != MembershipRole.Owner);

    // A role change that takes an elevated role away ends the person's sessions in the workspace, as disabling does: what
    // they opened as an owner or administrator (a realtime connection, a reset's recent re-authentication) ends with it.
    // Other role changes keep the sessions; every request reads the role again (SessionAuthMiddleware).
    internal static bool EndsSessions(UserManagementAction action, MembershipRole target, MembershipRole? newRole) => action switch
    {
        UserManagementAction.ChangeRole => target is MembershipRole.Owner or MembershipRole.Administrator && newRole is { } role && role != target,
        UserManagementAction.Disable or UserManagementAction.ResetPassword or UserManagementAction.ResetMfa or UserManagementAction.RevokeSessions => true,
        _ => false
    };
}
