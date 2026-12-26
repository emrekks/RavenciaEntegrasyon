using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L11-01 (owner, 25 Dec 2026): Ayarlar › Authenticator replaces the authenticator, turns it off and renews the recovery codes. Each of the
// three takes the password and a valid code (the app's or a recovery code) under the sign-in's own limits. Until then every one of them
// answered 409 CONCURRENCY_CONFLICT to the app's code: accepting it wrote the row's version past the change tracker. Every client has a
// network of its own, and every test its own users.
[Collection("postgres-integration")]
public sealed class AuthenticatorManagementPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Setup = "/api/v1/auth/mfa/setup";
    private const string Confirm = "/api/v1/auth/mfa/confirm";
    private const string Disable = "/api/v1/auth/mfa/disable";
    private const string Renew = "/api/v1/auth/recovery-codes/regenerate";
    private const string Password = ApiEndToEndFixture.Password;

    private sealed record Account(Guid Id, string Email);
    private sealed record Client(HttpClient Http, string Csrf);
    private sealed record Protected(Account Account, Client Here, byte[] Secret, string[] Codes);

    [PostgreSqlTheory]
    [InlineData(Setup, HttpStatusCode.OK)]
    [InlineData(Disable, HttpStatusCode.NoContent)]
    [InlineData(Renew, HttpStatusCode.OK)]
    public async Task ThePasswordAndTheAppsCode_AreAccepted_AndTheCodeOnlyOnce(string path, HttpStatusCode expected)
    {
        var user = await WithAuthenticator();
        var code = Code(user.Secret);
        await Status(expected, await Post(user.Here, path, new { password = Password, code }));
        // The step is spent for the account, whatever it was used for (after turning it off there is no code left to ask).
        if (path != Disable) await Refused("SECOND_FACTOR_FAILED", 401, await Post(user.Here, Renew, new { password = Password, code }));
    }

    // L01-4: a stored state this version does not know asks for the second factor, which still opens the account; with the secret gone too,
    // a code is refused with the reason, uncounted, and a recovery code still opens it.
    [PostgreSqlFact]
    public async Task AStateNotKnown_AsksForTheSecondFactor_AndIsNoDeadEnd()
    {
        var user = await WithAuthenticator();
        await InScope(db => db.Database.ExecuteSqlAsync($"""UPDATE iam.user_security SET "TotpState" = 'ACTIVE_V2' WHERE "UserId" = {user.Account.Id}"""));
        await Refused("MFA_CHALLENGE_INVALID", 400, await Challenge(user.Account, new { code = WrongCode(user.Secret) }));
        await Status(HttpStatusCode.OK, await Challenge(user.Account, new { code = Code(user.Secret) }));

        await InScope(db => db.Database.ExecuteSqlAsync($"""UPDATE iam.user_security SET "ProtectedTotpSecret" = NULL WHERE "UserId" = {user.Account.Id}"""));
        var client = await HalfSignedIn(user.Account, "MFA_CHALLENGE");
        for (var attempt = 0; attempt < 6; attempt++) await Refused("MFA_SECRET_MISSING", 409, await Post(client, "/api/v1/auth/mfa/challenge", new { code = Code(user.Secret, 1) }));
        await Status(HttpStatusCode.OK, await Post(client, "/api/v1/auth/mfa/challenge", new { recoveryCode = user.Codes[0] }));
    }

    [PostgreSqlTheory]
    [InlineData(Setup)]
    [InlineData(Disable)]
    [InlineData(Renew)]
    public async Task AWrongPasswordOrCode_IsRefused_ChangesNothing_AndIsRecorded(string path)
    {
        var user = await WithAuthenticator();
        var other = await SignIn(user.Account, user.Codes[0]);
        var before = await State(user.Account);
        await Refused("REAUTHENTICATION_FAILED", 401, await Post(user.Here, path, new { password = "Yanlis-Parola#2026", code = Code(user.Secret) }));
        await Refused("SECOND_FACTOR_FAILED", 401, await Post(user.Here, path, new { password = Password }));
        await Refused("SECOND_FACTOR_FAILED", 401, await Post(user.Here, path, new { password = Password, code = WrongCode(user.Secret) }));
        await Refused("SECOND_FACTOR_FAILED", 401, await Post(user.Here, path, new { password = Password, recoveryCode = user.Codes[0] }));
        Assert.Equal(before, await State(user.Account));
        await Status(HttpStatusCode.OK, await other.Http.GetAsync("/api/v1/auth/me"));
        Assert.Equal(
            [AuthAudit.ReauthenticationFailed, AuthAudit.MfaFailed, AuthAudit.MfaFailed, AuthAudit.MfaFailed],
            (await Audit(user.Account)).Select(x => x.Action).Where(x => x is AuthAudit.ReauthenticationFailed or AuthAudit.MfaFailed));
        // The right code was not spent by the refusal of the wrong password.
        await Status(HttpStatusCode.OK, await Post(user.Here, Renew, new { password = Password, code = Code(user.Secret) }));
    }

    // A recovery code of somebody else, even of the same workspace, is not one of this account's.
    [PostgreSqlFact]
    public async Task ARecoveryCode_WorksOnce_AndOnlyForItsOwner()
    {
        var user = await WithAuthenticator();
        var stranger = await WithAuthenticator();
        await Refused("SECOND_FACTOR_FAILED", 401, await Post(user.Here, Setup, new { password = Password, recoveryCode = stranger.Codes[0] }));
        await Status(HttpStatusCode.OK, await Post(user.Here, Setup, new { password = Password, recoveryCode = user.Codes[0] }));
        await Refused("SECOND_FACTOR_FAILED", 401, await Post(user.Here, Setup, new { password = Password, recoveryCode = user.Codes[0] }));
        Assert.Equal(9, (await SecurityStatus(user.Here)).GetProperty("recoveryCodesRemaining").GetInt32());
        Assert.Equal(10, (await SecurityStatus(stranger.Here)).GetProperty("recoveryCodesRemaining").GetInt32());
    }

    // The sign-in's own counters: wrong codes and passwords here block the network for the sign-in too, and the fifth wrong code ends the session.
    [PostgreSqlFact]
    public async Task TheFifthWrongCode_EndsTheSession_AndBlocksTheSignInFromThatNetwork()
    {
        var user = await WithAuthenticator();
        foreach (var path in new[] { Setup, Disable, Renew, Disable })
            await Refused("SECOND_FACTOR_FAILED", 401, await Post(user.Here, path, new { password = Password, code = WrongCode(user.Secret) }));
        await Refused("MFA_ATTEMPTS_EXCEEDED", 401, await Post(user.Here, Renew, new { password = Password, code = WrongCode(user.Secret) }));
        await Status(HttpStatusCode.Unauthorized, await user.Here.Http.GetAsync("/api/v1/auth/me"));
        await Refused("INVALID_CREDENTIALS", 401, await Post(user.Here with { Csrf = await fixture.Host!.CsrfAsync(user.Here.Http) }, "/api/v1/auth/login", new { email = user.Account.Email, password = Password }));
        // Another network of the owner still signs in.
        await SignIn(user.Account, user.Codes[0]);
    }

    [PostgreSqlFact]
    public async Task FiveWrongPasswords_BlockTheNetwork_AlsoForTheRightOne()
    {
        var user = await WithAuthenticator();
        for (var attempt = 0; attempt < 5; attempt++)
            await Refused("REAUTHENTICATION_FAILED", 401, await Post(user.Here, Disable, new { password = "Yanlis-Parola#2026", code = Code(user.Secret) }));
        await Refused("REAUTHENTICATION_FAILED", 401, await Post(user.Here, Disable, new { password = Password, code = Code(user.Secret) }));
        Assert.Equal("ENABLED", (await SecurityStatus(user.Here)).GetProperty("totpState").GetString());
        Assert.Contains(AuthAudit.AccountLockedOut, (await Audit(user.Account)).Select(x => x.Action));
    }

    [PostgreSqlFact]
    public async Task TurningItOff_ForgetsTheSecretAndTheCodes_AndEndsTheOtherSessionsWithTheirPhones()
    {
        var user = await WithAuthenticator();
        var neighbour = await WithAuthenticator();
        var other = await SignIn(user.Account, user.Codes[0]);
        var (mine, theirs, neighbours) = (await Phone(user.Here), await Phone(other), await Phone(neighbour.Here));
        await Status(HttpStatusCode.NoContent, await Post(user.Here, Disable, new { password = Password, code = Code(user.Secret) }));

        await Status(HttpStatusCode.Unauthorized, await other.Http.GetAsync("/api/v1/auth/me"));
        await Status(HttpStatusCode.OK, await user.Here.Http.GetAsync("/api/v1/auth/me"));
        await Status(HttpStatusCode.OK, await neighbour.Here.Http.GetAsync("/api/v1/auth/me"));
        Assert.Equal((true, false, true), (await Registered(mine), await Registered(theirs), await Registered(neighbours)));
        await InScope(async db =>
        {
            var security = await db.UserSecurities.AsNoTracking().SingleAsync(x => x.UserId == user.Account.Id);
            Assert.Equal((TotpState.Disabled, null, null, null), (security.TotpState, security.ProtectedTotpSecret, security.PendingProtectedTotpSecret, security.RecoveryBatchId));
            Assert.False(await db.RecoveryCodes.AnyAsync(x => x.UserId == user.Account.Id && x.InvalidatedAt == null));
            Assert.Equal(10, await db.RecoveryCodes.CountAsync(x => x.UserId == neighbour.Account.Id && x.InvalidatedAt == null && x.UsedAt == null));
        });
        var entry = Assert.Single(await Audit(user.Account), x => x.Action == AuthAudit.MfaDisabled);
        Assert.StartsWith("recovery-codes-invalidated; other-sessions-revoked=1", entry.Reason, StringComparison.Ordinal);
        // The password alone signs in again.
        await SignIn(user.Account, recoveryCode: null);
    }

    // Until the new app's code is accepted nothing of the old one changes: an abandoned replacement locks nobody out.
    [PostgreSqlFact]
    public async Task AReplacement_KeepsTheOldAuthenticator_UntilTheNewCodeIsAccepted()
    {
        var user = await WithAuthenticator();
        var other = await SignIn(user.Account, user.Codes[0]);
        var (mine, theirs) = (await Phone(user.Here), await Phone(other));
        var next = await ApiSecurityEndToEndTests.StartSetupAsync(user.Here.Http, user.Here.Csrf, new { password = Password, code = Code(user.Secret) });
        await Refused("MFA_CODE_INVALID", 400, await Post(user.Here, Confirm, new { code = WrongCode(next) }));
        await Refused("MFA_CODE_INVALID", 400, await Post(user.Here, Confirm, new { code = Code(user.Secret, 1) }));

        await Status(HttpStatusCode.OK, await other.Http.GetAsync("/api/v1/auth/me"));
        Assert.True(await Registered(theirs));
        Assert.Equal("ENABLED", (await SecurityStatus(user.Here)).GetProperty("totpState").GetString());
        await Refused("MFA_CHALLENGE_INVALID", 400, await Challenge(user.Account, new { code = Code(next) }));
        await SignIn(user.Account, user.Codes[1]);
        await Status(HttpStatusCode.OK, await Challenge(user.Account, new { code = Code(user.Secret, 1) }));

        var codes = await ApiSecurityEndToEndTests.ConfirmAsync(user.Here.Http, user.Here.Csrf, next);
        Assert.Equal(10, codes.Except(user.Codes).Count());
        await Status(HttpStatusCode.Unauthorized, await other.Http.GetAsync("/api/v1/auth/me"));
        await Status(HttpStatusCode.OK, await user.Here.Http.GetAsync("/api/v1/auth/me"));
        Assert.Equal((true, false), (await Registered(mine), await Registered(theirs)));
        await Refused("MFA_CHALLENGE_INVALID", 400, await Challenge(user.Account, new { code = Code(user.Secret, 1) }));
        await Refused("MFA_CHALLENGE_INVALID", 400, await Challenge(user.Account, new { recoveryCode = user.Codes[2] }));
        await Status(HttpStatusCode.OK, await Challenge(user.Account, new { code = Code(next, 1) }));
        Assert.Contains(await Audit(user.Account), x => x.Action == AuthAudit.MfaReplaced && x.Reason!.Contains("other-sessions-revoked=4", StringComparison.Ordinal));
        await InScope(async db => Assert.Null((await db.UserSecurities.AsNoTracking().SingleAsync(x => x.UserId == user.Account.Id)).PendingProtectedTotpSecret));
    }

    [PostgreSqlFact]
    public async Task AReplacementNotConfirmedInTime_IsOver_AndTheOldAuthenticatorStays()
    {
        var user = await WithAuthenticator();
        var next = await ApiSecurityEndToEndTests.StartSetupAsync(user.Here.Http, user.Here.Csrf, new { password = Password, code = Code(user.Secret) });
        await InScope(db => db.UserSecurities.Where(x => x.UserId == user.Account.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.PendingEnrollmentExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
        await Refused("MFA_ENROLLMENT_NOT_PENDING", 409, await Post(user.Here, Confirm, new { code = Code(next) }));
        await Status(HttpStatusCode.OK, await Challenge(user.Account, new { code = Code(user.Secret, 1) }));
    }

    // Shown in the one answer and kept as digests; every earlier code stops working, the other sessions stay.
    [PostgreSqlFact]
    public async Task RenewedRecoveryCodes_AreShownOnce_KeptAsDigests_AndRetireTheEarlierOnes()
    {
        var user = await WithAuthenticator();
        var other = await SignIn(user.Account, user.Codes[0]);
        var key = Guid.NewGuid().ToString();
        var request = ApiTestHost.Json(HttpMethod.Post, Renew, user.Here.Csrf, new { password = Password, code = Code(user.Secret) });
        request.Headers.Add("Idempotency-Key", key);
        var codes = Codes(await Read(await user.Here.Http.SendAsync(request)));
        Assert.Equal(10, codes.Distinct().Count());
        Assert.Empty(codes.Intersect(user.Codes));
        await Refused("MFA_CHALLENGE_INVALID", 400, await Challenge(user.Account, new { recoveryCode = user.Codes[1] }));
        await Status(HttpStatusCode.OK, await other.Http.GetAsync("/api/v1/auth/me"));
        var status = await SecurityStatus(user.Here);
        Assert.Equal(["totpState", "recoveryCodesRemaining", "mfaRequired"], status.EnumerateObject().Select(x => x.Name));
        Assert.Equal(10, status.GetProperty("recoveryCodesRemaining").GetInt32());
        await InScope(async db =>
        {
            var digests = await db.RecoveryCodes.Where(x => x.UserId == user.Account.Id).Select(x => x.CodeDigest).ToListAsync();
            Assert.Equal(20, digests.Count);
            Assert.DoesNotContain(digests, digest => codes.Any(code => digest.Contains(RecoveryCodes.Canonical(code), StringComparison.OrdinalIgnoreCase)));
            // Sign-in routes keep no answer for a repeated key, so the codes are in no idempotency record either.
            Assert.False(await db.ApiIdempotencyRecords.AnyAsync(x => x.TenantId == fixture.TenantId && (x.RouteTemplate == Renew || x.IdempotencyKey.Contains(key))));
        });
        await SignIn(user.Account, codes[0]);
    }

    // Two renewals that have both spent their code and wait for the same set (held here by row locks): one is refused as a conflict, so the ten
    // codes a person was shown are the valid ones. Each waits for its own code first, so neither can retire the other's before it is spent.
    [PostgreSqlFact]
    public async Task OfTwoRenewalsAtOnce_OneIsRefused()
    {
        var user = await WithAuthenticator();
        var hasher = fixture.Host!.Services.GetRequiredService<TokenHasher>();
        var spent = user.Codes.Take(2).SelectMany(code => RecoveryCodes.Digests(hasher, code)).ToArray();
        await using var set = await Hold($"""SELECT 1 FROM iam.recovery_codes WHERE "UserId" = {user.Account.Id} AND NOT ("CodeDigest" = ANY({spent})) FOR UPDATE""");
        await using var own = await Hold($"""SELECT 1 FROM iam.recovery_codes WHERE "UserId" = {user.Account.Id} AND "CodeDigest" = ANY({spent}) FOR UPDATE""");
        var renewals = user.Codes.Take(2).Select(code => Post(user.Here, Renew, new { password = Password, recoveryCode = code })).ToArray();
        await own.Behind(2);
        await own.Release();
        await set.Behind(2);
        await set.Release();
        var answers = await Task.WhenAll(renewals);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(x => x.StatusCode).Order());
        var codes = Codes(await Read(answers.Single(x => x.IsSuccessStatusCode)));
        await InScope(async db => Assert.Equal(10, await db.RecoveryCodes.CountAsync(x => x.UserId == user.Account.Id && x.InvalidatedAt == null && x.UsedAt == null)));
        await SignIn(user.Account, codes[0]);
    }

    // A request that read the old authenticator just before its replacement was confirmed goes on after it: the old app's code is refused, the new
    // authenticator and the recovery codes its owner was shown stay.
    [PostgreSqlTheory]
    [InlineData(Setup)]
    [InlineData(Disable)]
    [InlineData(Renew)]
    public async Task ACodeOfTheOldApp_IsRefused_WhenTheReplacementIsConfirmedMeanwhile(string path)
    {
        var user = await WithAuthenticator();
        var other = await SignIn(user.Account, user.Codes[0]);
        var next = await ApiSecurityEndToEndTests.StartSetupAsync(user.Here.Http, user.Here.Csrf, new { password = Password, recoveryCode = user.Codes[1] });
        await using var row = await HoldSecurity(user);
        var confirming = Post(user.Here, Confirm, new { code = Code(next) });
        await row.Behind(1);
        // The step after the one the confirmation accepts, so the step alone would let it through.
        var late = Post(other, path, new { password = Password, code = Code(user.Secret, 1) });
        await row.Behind(2);
        await row.Release();
        var codes = Codes(await Read(await confirming));
        await Refused("SECOND_FACTOR_FAILED", 401, await late);
        var status = await SecurityStatus(user.Here);
        Assert.Equal(("ENABLED", 10), (status.GetProperty("totpState").GetString(), status.GetProperty("recoveryCodesRemaining").GetInt32()));
        Assert.Null((await State(user.Account)).Item3);
        await SignIn(user.Account, codes[0]);
    }

    // The same between the spending of the code and the reading of the row that follows it: the confirmation runs whole in that gap.
    [PostgreSqlTheory]
    [InlineData(Setup)]
    [InlineData(Disable)]
    [InlineData(Renew)]
    public async Task ACodeOfTheOldApp_IsRefused_WhenTheReplacementIsConfirmedRightAfterItIsSpent(string path)
    {
        var gap = new AfterACodeIsSpent();
        using var host = fixture.Host!.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(gap))));
        var user = await WithAuthenticator(host);
        var other = await SignIn(user.Account, user.Codes[0], host);
        var next = await ApiSecurityEndToEndTests.StartSetupAsync(user.Here.Http, user.Here.Csrf, new { password = Password, recoveryCode = user.Codes[1] });
        string[] codes = [];
        gap.Once = async () => codes = await ApiSecurityEndToEndTests.ConfirmAsync(user.Here.Http, user.Here.Csrf, next);
        await Refused("SECOND_FACTOR_FAILED", 401, await Post(other, path, new { password = Password, code = Code(user.Secret) }));
        Assert.Equal(10, codes.Length);
        var status = await SecurityStatus(user.Here);
        Assert.Equal(("ENABLED", 10), (status.GetProperty("totpState").GetString(), status.GetProperty("recoveryCodesRemaining").GetInt32()));
        Assert.Null((await State(user.Account)).Item3);
    }

    // A wrong password whose request read the user before every session was ended is counted after it (held here by a row lock): counting writes
    // the whole user row, and must not bring the earlier session version back.
    [PostgreSqlTheory]
    [InlineData("confirm")]
    [InlineData("disable")]
    [InlineData("administrator")]
    [InlineData("break-glass")]
    public async Task AWrongPasswordCountedLate_DoesNotBringTheEarlierSessionVersionBack(string change)
    {
        var user = await WithAuthenticator();
        var next = change == "confirm" ? await ApiSecurityEndToEndTests.StartSetupAsync(user.Here.Http, user.Here.Csrf, new { password = Password, recoveryCode = user.Codes[0] }) : [];
        var (admin, adminCsrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        signIn.Dispose();
        var guest = fixture.Host!.ClientFromOwnNetwork();
        var late = new Client(guest, await fixture.Host.CsrfAsync(guest));
        var before = await SessionVersion(user.Account);
        await using var row = await Hold($"""SELECT 1 FROM iam.users WHERE "Id" = {user.Account.Id} FOR UPDATE""");
        var changing = change switch
        {
            "confirm" => Accepted(Post(user.Here, Confirm, new { code = Code(next) })),
            "disable" => Accepted(Post(user.Here, Disable, new { password = Password, recoveryCode = user.Codes[1] })),
            "administrator" => Accepted(Post(new Client(admin, adminCsrf), $"/api/v1/settings/users/{user.Account.Id}/mfa-reset", new { password = Password })),
            _ => BreakGlassReset(user.Account)
        };
        await row.Behind(1);
        var counting = Post(late, "/api/v1/auth/login", new { email = user.Account.Email, password = "Yanlis-Parola#2026" });
        await row.Behind(2);
        await row.Release();
        await changing;
        using (var refused = await counting) Assert.False(refused.IsSuccessStatusCode);
        Assert.Equal(before + 1, await SessionVersion(user.Account));
        await Status(change is "confirm" or "disable" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, await user.Here.Http.GetAsync("/api/v1/auth/me"));

        static async Task Accepted(Task<HttpResponseMessage> answer)
        {
            using var response = await answer;
            Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }
    }

    [PostgreSqlFact]
    public async Task OneCodeUsedTwiceAtOnce_IsAcceptedOnce()
    {
        var user = await WithAuthenticator();
        await using var row = await HoldSecurity(user);
        var code = Code(user.Secret);
        var uses = new[] { Post(user.Here, Setup, new { password = Password, code }), Post(user.Here, Renew, new { password = Password, code }) };
        await row.Behind(2);
        await row.Release();
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Unauthorized], (await Task.WhenAll(uses)).Select(x => x.StatusCode).Order());
    }

    // Whichever saves first stands whole; the other is refused, never half applied.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TurningItOffWhileAReplacementIsConfirmed_LeavesOneOfTheTwo(bool replacementFirst)
    {
        var user = await WithAuthenticator();
        var next = await ApiSecurityEndToEndTests.StartSetupAsync(user.Here.Http, user.Here.Csrf, new { password = Password, recoveryCode = user.Codes[0] });
        await using var row = await HoldSecurity(user);
        Task<HttpResponseMessage> Replace() => Post(user.Here, Confirm, new { code = Code(next) });
        Task<HttpResponseMessage> TurnOff() => Post(user.Here, Disable, new { password = Password, recoveryCode = user.Codes[1] });
        var first = replacementFirst ? Replace() : TurnOff();
        await row.Behind(1);
        var second = replacementFirst ? TurnOff() : Replace();
        await row.Behind(2);
        await row.Release();
        using (var accepted = await first) Assert.True(accepted.IsSuccessStatusCode, $"{accepted.StatusCode}");
        await Refused("CONCURRENCY_CONFLICT", 409, await second);
        var (state, secret, pending, batch, valid) = await State(user.Account);
        Assert.Equal((replacementFirst ? TotpState.Enabled : TotpState.Disabled, replacementFirst, true, replacementFirst, replacementFirst ? 10 : 0),
            (state, secret is not null, pending is null, batch is not null, valid));
    }

    // The last step counts like the sign-in too, in whichever of the person's sessions it is tried: every wrong code is recorded, the fifth ends
    // that session and blocks its network, and the one who started the change still finishes it.
    [PostgreSqlFact]
    public async Task WrongCodesOfTheNewApp_CountAndAreRecorded_AndTheFifthEndsTheSession()
    {
        var user = await WithAuthenticator();
        var other = await SignIn(user.Account, user.Codes[0]);
        var next = await ApiSecurityEndToEndTests.StartSetupAsync(user.Here.Http, user.Here.Csrf, new { password = Password, code = Code(user.Secret) });
        for (var attempt = 1; attempt < 5; attempt++) await Refused("MFA_CODE_INVALID", 400, await Post(other, Confirm, new { code = WrongCode(next) }));
        await Refused("MFA_ATTEMPTS_EXCEEDED", 401, await Post(other, Confirm, new { code = WrongCode(next) }));
        await Status(HttpStatusCode.Unauthorized, await other.Http.GetAsync("/api/v1/auth/me"));
        await Refused("INVALID_CREDENTIALS", 401, await Post(other with { Csrf = await fixture.Host!.CsrfAsync(other.Http) }, "/api/v1/auth/login", new { email = user.Account.Email, password = Password }));
        var audit = await Audit(user.Account);
        Assert.Equal(["new-totp; attempt=1", "new-totp; attempt=2", "new-totp; attempt=3", "new-totp; attempt=4", "new-totp; attempt=5"],
            audit.Where(x => x.Action == AuthAudit.MfaFailed).Select(x => x.Reason![..x.Reason!.LastIndexOf(';')]));
        Assert.Contains(AuthAudit.AccountLockedOut, audit.Select(x => x.Action));
        await ApiSecurityEndToEndTests.ConfirmAsync(user.Here.Http, user.Here.Csrf, next);
    }

    // Nothing to turn off (a repeat, or an account that never had one): refused, no session ended and no "turned off" in the audit trail. The
    // password is still checked first.
    [PostgreSqlFact]
    public async Task TurningOffWhatIsNotOn_IsRefused_AndEndsNothing()
    {
        var user = await WithAuthenticator();
        await Status(HttpStatusCode.NoContent, await Post(user.Here, Disable, new { password = Password, code = Code(user.Secret) }));
        var other = await SignIn(user.Account, recoveryCode: null);
        var phone = await Phone(other);
        await Refused("REAUTHENTICATION_FAILED", 401, await Post(user.Here, Disable, new { password = "Yanlis-Parola#2026" }));
        await Refused("MFA_NOT_ENABLED", 409, await Post(user.Here, Disable, new { password = Password }));
        await Status(HttpStatusCode.OK, await other.Http.GetAsync("/api/v1/auth/me"));
        Assert.True(await Registered(phone));
        Assert.Single(await Audit(user.Account), x => x.Action == AuthAudit.MfaDisabled);
    }

    // The authenticator is the person's own: the role in the workspace does not matter.
    [PostgreSqlFact]
    public async Task AReadOnlyUser_ManagesTheirOwnAuthenticator()
    {
        var user = await WithAuthenticator(role: MembershipRole.ReadOnly);
        var codes = Codes(await Read(await Post(user.Here, Renew, new { password = Password, code = Code(user.Secret) })));
        var next = await ApiSecurityEndToEndTests.StartSetupAsync(user.Here.Http, user.Here.Csrf, new { password = Password, recoveryCode = codes[0] });
        codes = await ApiSecurityEndToEndTests.ConfirmAsync(user.Here.Http, user.Here.Csrf, next);
        await Status(HttpStatusCode.NoContent, await Post(user.Here, Disable, new { password = Password, recoveryCode = codes[0] }));
    }

    // Before the second factor, and before a required password change, a session changes none of it, the right password and code or not.
    [PostgreSqlFact]
    public async Task AHalfSignedInSession_ChangesNothing()
    {
        var user = await WithAuthenticator();
        await InScope(db => db.Users.Where(x => x.Id == user.Account.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ForcePasswordChange, true)));
        var before = await State(user.Account);
        var half = await HalfSignedIn(user.Account, "MFA_CHALLENGE");
        foreach (var path in new[] { Setup, Disable, Renew }) await Refused("SESSION_STATE_FORBIDDEN", 403, await Post(half, path, new { password = Password, recoveryCode = user.Codes[0] }));
        Assert.Equal(before, await State(user.Account));
        var challenged = await Read(await Post(half, "/api/v1/auth/mfa/challenge", new { recoveryCode = user.Codes[0] }));
        Assert.Equal("PASSWORD_CHANGE_REQUIRED", challenged.GetProperty("state").GetString());
        before = await State(user.Account);
        foreach (var path in new[] { Setup, Disable, Renew }) await Refused("SESSION_STATE_FORBIDDEN", 403, await Post(half, path, new { password = Password, recoveryCode = user.Codes[1] }));
        Assert.Equal(before, await State(user.Account));
    }

    // The server's own switch, whatever the workspace says.
    [PostgreSqlTheory]
    [InlineData(MembershipRole.Administrator, true)]
    [InlineData(MembershipRole.Operations, false)]
    public async Task WhereTheServerRequiresIt_ItIsNotTurnedOff(MembershipRole role, bool required)
    {
        using var host = fixture.Host!.WithWebHostBuilder(builder => builder.UseSetting(TenantSecurityPolicy.ServerSettingKey, "true"));
        var user = await WithAuthenticator(host, role);
        Assert.Equal(required, (await SecurityStatus(user.Here)).GetProperty("mfaRequired").GetBoolean());
        var answer = await Post(user.Here, Disable, new { password = Password, code = Code(user.Secret) });
        if (required) await Refused("MFA_DISABLE_NOT_ALLOWED", 409, answer);
        else await Status(HttpStatusCode.NoContent, answer);
    }

    // The authenticator is the account's: any workspace that asks it of the account's role there keeps it on, also while signed into another.
    [PostgreSqlTheory]
    [InlineData(MembershipRole.Owner, RecordStatus.Active, true)]
    [InlineData(MembershipRole.Administrator, RecordStatus.Active, true)]
    [InlineData(MembershipRole.Operations, RecordStatus.Active, false)]
    [InlineData(MembershipRole.Owner, RecordStatus.Disabled, false)]
    public async Task WhereItIsRequired_ItIsNotTurnedOff(MembershipRole role, RecordStatus membership, bool required)
    {
        var user = await WithAuthenticator();
        var now = DateTimeOffset.UtcNow;
        var strict = new Tenant { Id = Guid.CreateVersion7(), Code = $"strict-{Guid.NewGuid():N}"[..20], DisplayName = "Zorunlu", CreatedAt = now, UpdatedAt = now };
        await InScope(async db =>
        {
            db.Tenants.Add(strict);
            await db.SaveChangesAsync();
            db.TenantSettings.Add(new TenantSetting { TenantId = strict.Id, Key = TenantSecurityPolicy.SettingKey, ValueJson = TenantSecurityPolicy.Serialize(true), UpdatedAt = now, Version = 1 });
            db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = strict.Id, UserId = user.Account.Id, Role = role, Status = membership, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        });
        Assert.Equal(required, (await SecurityStatus(user.Here)).GetProperty("mfaRequired").GetBoolean());
        var code = Code(user.Secret);
        if (!required)
        {
            await Status(HttpStatusCode.NoContent, await Post(user.Here, Disable, new { password = Password, code }));
            return;
        }
        await Refused("MFA_DISABLE_NOT_ALLOWED", 409, await Post(user.Here, Disable, new { password = Password, code }));
        Assert.Equal("ENABLED", (await SecurityStatus(user.Here)).GetProperty("totpState").GetString());
        // The refusal spent no code; replacing it and renewing the codes stay possible.
        await Status(HttpStatusCode.OK, await Post(user.Here, Renew, new { password = Password, code }));
        await Status(HttpStatusCode.OK, await Post(user.Here, Setup, new { password = Password, code = Code(user.Secret, 1) }));
    }

    // Every line the host logs and every audit row of the whole round, right and wrong answers alike.
    [PostgreSqlFact]
    public async Task NoSecret_ReachesTheLogOrTheAuditTrail()
    {
        var lines = new ConcurrentQueue<string>();
        // The API logs through Serilog, which takes no further provider: the factory itself is replaced, at the lowest level.
        using var host = fixture.Host!.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<ILoggerFactory>(_ => new LoggerFactory([new CaptureProvider(lines)], new LoggerFilterOptions { MinLevel = LogLevel.Trace }))));
        var user = await WithAuthenticator(host);
        var secrets = new List<string> { Password, "Yanlis-Parola#2026", Convert.ToBase64String(user.Secret), AuthEndpoints.Base32(user.Secret), AuthEndpoints.GroupedKey(AuthEndpoints.Base32(user.Secret)) };
        secrets.AddRange(user.Codes);
        var digits = new List<string>();
        string Sent(string code) { digits.Add(code); return code; }
        var answers = new List<string>
        {
            await Text(await Post(user.Here, Disable, new { password = "Yanlis-Parola#2026", code = Sent(Code(user.Secret)) })),
            await Text(await Post(user.Here, Disable, new { password = Password, recoveryCode = "ZZZZ-ZZZZ-ZZZZ" })),
        };
        secrets.Add("ZZZZ-ZZZZ-ZZZZ");
        secrets.AddRange(Codes(await Read(await Post(user.Here, Renew, new { password = Password, code = Sent(Code(user.Secret)) }))));
        var next = await ApiSecurityEndToEndTests.StartSetupAsync(user.Here.Http, user.Here.Csrf, new { password = Password, code = Sent(Code(user.Secret, 1)) });
        answers.Add(await Text(await Post(user.Here, Confirm, new { code = Sent(WrongCode(next)) })));
        secrets.AddRange([AuthEndpoints.Base32(next), AuthEndpoints.GroupedKey(AuthEndpoints.Base32(next))]);
        var last = Codes(await Read(await Post(user.Here, Confirm, new { code = Sent(Code(next)) })));
        secrets.AddRange(last);
        await Status(HttpStatusCode.NoContent, await Post(user.Here, Disable, new { password = Password, recoveryCode = last[0] }));

        var audit = await Audit(user.Account);
        foreach (var action in new[] { AuthAudit.ReauthenticationFailed, AuthAudit.MfaFailed, AuthAudit.RecoveryCodesRegenerated, AuthAudit.MfaSetupStarted, AuthAudit.MfaReplaced, AuthAudit.MfaDisabled })
        {
            Assert.Contains(audit, x => x.Action == action && x.ActorUserId == user.Account.Id && x.TenantId == fixture.TenantId);
            Assert.Contains(lines, line => line.Contains(action, StringComparison.Ordinal));
        }
        var written = string.Join('\n', lines.Concat(answers).Concat(audit.Select(x => $"{x.Reason} {x.TargetId}")));
        Assert.All(secrets.Select((value, index) => (value, index)), secret => Assert.False(written.Contains(secret.value, StringComparison.OrdinalIgnoreCase), $"secret #{secret.index} was written"));
        // Six digits also occur inside longer numbers and ids, so a code is looked for standing alone.
        Assert.Equal(5, digits.Count);
        Assert.All(digits.Select((value, index) => (value, index)), code => Assert.False(Regex.IsMatch(written, $"(?<![0-9A-Za-z.]){code.value}(?![0-9A-Za-z])"), $"code #{code.index} was written"));
    }

    private static string Code(byte[] secret, int ahead = 0) => TotpService.Generate(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / TotpService.StepSeconds + ahead);

    // Six digits none of the steps around now gives.
    private static string WrongCode(byte[] secret)
    {
        var valid = Enumerable.Range(-3, 7).Select(ahead => Code(secret, ahead)).ToHashSet();
        return Enumerable.Range(100_000, 20).Select(value => $"{value}").First(value => !valid.Contains(value));
    }

    // A user (operations unless said otherwise) signed in on a client of their own, with a confirmed authenticator whose accepted step lies in the past.
    private async Task<Protected> WithAuthenticator(WebApplicationFactory<SessionAuthMiddleware>? host = null, MembershipRole role = MembershipRole.Operations)
    {
        var (id, now) = (Guid.CreateVersion7(), DateTimeOffset.UtcNow);
        var account = new Account(id, $"mfa-{id:N}@example.invalid");
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var created = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(
                new ApplicationUser { Id = id, UserName = account.Email, Email = account.Email, DisplayName = "Mfa", ForcePasswordChange = false, CreatedAt = now, UpdatedAt = now }, Password);
            Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(error => error.Description)));
            db.UserSecurities.Add(new UserSecurity { UserId = id, TotpState = TotpState.Disabled });
            db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, UserId = id, Role = role, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }
        var here = await SignIn(account, recoveryCode: null, host);
        var secret = await ApiSecurityEndToEndTests.StartSetupAsync(here.Http, here.Csrf, new { password = Password });
        var codes = await ApiSecurityEndToEndTests.ConfirmAsync(here.Http, here.Csrf, secret);
        await InScope(db => db.UserSecurities.Where(x => x.UserId == id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastAcceptedTimeStep, x => x.LastAcceptedTimeStep - 5)));
        return new Protected(account, here, secret, codes);
    }

    private async Task<Client> SignIn(Account account, string? recoveryCode, WebApplicationFactory<SessionAuthMiddleware>? host = null)
    {
        var client = await HalfSignedIn(account, recoveryCode is null ? "ACTIVE" : "MFA_CHALLENGE", host);
        if (recoveryCode is not null) await Status(HttpStatusCode.OK, await Post(client, "/api/v1/auth/mfa/challenge", new { recoveryCode }));
        return client;
    }

    private async Task<HttpResponseMessage> Challenge(Account account, object body) => await Post(await HalfSignedIn(account, "MFA_CHALLENGE"), "/api/v1/auth/mfa/challenge", body);

    private async Task<Client> HalfSignedIn(Account account, string state, WebApplicationFactory<SessionAuthMiddleware>? host = null)
    {
        var http = host?.CreateClient() ?? fixture.Host!.ClientFromOwnNetwork();
        var client = new Client(http, await fixture.Host!.CsrfAsync(http));
        Assert.Equal(state, (await Read(await Post(client, "/api/v1/auth/login", new { email = account.Email, password = Password }))).GetProperty("state").GetString());
        return client;
    }

    private static Task<HttpResponseMessage> Post(Client client, string path, object body) => client.Http.SendAsync(ApiTestHost.Json(HttpMethod.Post, path, client.Csrf, body));

    private static async Task<string> Text(HttpResponseMessage response)
    {
        using (response) return await response.Content.ReadAsStringAsync();
    }

    private static async Task Status(HttpStatusCode expected, HttpResponseMessage response)
    {
        var status = response.StatusCode;
        Assert.True(status == expected, $"{(int)status}: {await Text(response)}");
    }

    private static async Task Refused(string code, int status, HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(code, (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
            Assert.Equal(status, (int)response.StatusCode);
        }
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }

    private static string[] Codes(JsonElement answer) => [.. answer.GetProperty("recoveryCodes").EnumerateArray().Select(x => x.GetString()!)];

    private static async Task<JsonElement> SecurityStatus(Client client) => await Read(await client.Http.GetAsync("/api/v1/auth/security-status"));

    private static async Task<string> Phone(Client client)
    {
        var token = PushDevicePostgreSqlTests.NewToken();
        await Status(HttpStatusCode.NoContent, await client.Http.SendAsync(ApiTestHost.Json(HttpMethod.Put, "/api/v1/notifications/push/device", client.Csrf, new { token, environment = "PRODUCTION" })));
        return token;
    }

    private async Task<bool> Registered(string token)
    {
        var found = false;
        await InScope(async db => found = await db.PushDevices.AnyAsync(x => x.DeviceToken == token));
        return found;
    }

    private async Task<(TotpState, string?, string?, Guid?, int)> State(Account account)
    {
        (TotpState, string?, string?, Guid?, int) state = default;
        await InScope(async db =>
        {
            var security = await db.UserSecurities.AsNoTracking().SingleAsync(x => x.UserId == account.Id);
            state = (security.TotpState, security.ProtectedTotpSecret, security.PendingProtectedTotpSecret, security.RecoveryBatchId, await db.RecoveryCodes.CountAsync(x => x.UserId == account.Id && x.InvalidatedAt == null && x.UsedAt == null));
        });
        return state;
    }

    private async Task<List<AuditLog>> Audit(Account account)
    {
        List<AuditLog> entries = [];
        await InScope(async db => entries = await db.AuditLogs.AsNoTracking().Where(x => x.ActorUserId == account.Id).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync());
        return entries;
    }

    private async Task InScope(Func<AppDbContext, Task> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private async Task<long> SessionVersion(Account account)
    {
        long version = 0;
        await InScope(async db => version = await db.Users.Where(x => x.Id == account.Id).Select(x => x.SessionVersion).SingleAsync());
        return version;
    }

    private async Task BreakGlassReset(Account account)
    {
        const string authorization = "MARKETPLACEHUB_BREAK_GLASS_AUTHORIZED";
        var before = Environment.GetEnvironmentVariable(authorization);
        Environment.SetEnvironmentVariable(authorization, "true");
        try
        {
            await using var scope = fixture.Host!.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<BreakGlassService>().ResetMfaAsync(account.Email, "session version test", CancellationToken.None);
        }
        finally { Environment.SetEnvironmentVariable(authorization, before); }
    }

    // Runs once, inside the request that has just spent a code of the app and before it goes on.
    private sealed class AfterACodeIsSpent : DbCommandInterceptor
    {
        public Func<Task>? Once { get; set; }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Once is { } work && command.CommandText.Contains("UPDATE iam.user_security", StringComparison.Ordinal) && command.CommandText.Contains("LastAcceptedTimeStep", StringComparison.Ordinal))
            {
                Once = null;
                await work();
            }
            return result;
        }
    }

    private Task<HeldRows> HoldSecurity(Protected user) => Hold($"""SELECT 1 FROM iam.user_security WHERE "UserId" = {user.Account.Id} FOR UPDATE""");

    private async Task<HeldRows> Hold(FormattableString rows)
    {
        var (holder, watcher) = (fixture.Host!.Services.CreateAsyncScope(), fixture.Host.Services.CreateAsyncScope());
        var db = holder.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(rows);
        var pid = await db.Database.SqlQuery<int>($"""SELECT pg_backend_pid() AS "Value" """).SingleAsync();
        return new HeldRows(holder, watcher, pid);
    }

    // Rows locked by a transaction of the test, and the requests that wait for them, directly or behind one another. Watched from a second
    // connection: the holding transaction sees one and the same picture of the activity until it ends.
    private sealed class HeldRows(AsyncServiceScope holder, AsyncServiceScope watcher, int pid) : IAsyncDisposable
    {
        public async Task Behind(int requests)
        {
            var db = watcher.ServiceProvider.GetRequiredService<AppDbContext>();
            for (var until = DateTime.UtcNow.AddSeconds(30); ; await Task.Delay(20))
            {
                var waiting = await db.Database.SqlQuery<int>($"""
                    WITH RECURSIVE waits(pid) AS (
                        SELECT {pid}::int
                        UNION
                        SELECT activity.pid FROM pg_stat_activity activity JOIN waits ON waits.pid = ANY(pg_blocking_pids(activity.pid)))
                    SELECT count(*)::int - 1 AS "Value" FROM waits
                    """).SingleAsync();
                if (waiting >= requests) return;
                Assert.True(DateTime.UtcNow < until, $"{waiting} of {requests} requests wait for the held rows.");
            }
        }

        public Task Release() => holder.ServiceProvider.GetRequiredService<AppDbContext>().Database.RollbackTransactionAsync();

        public async ValueTask DisposeAsync()
        {
            await holder.DisposeAsync();
            await watcher.DisposeAsync();
        }
    }

    private sealed class CaptureProvider(ConcurrentQueue<string> lines) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Capture(lines);
        public void Dispose() { }

        private sealed class Capture(ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => lines.Enqueue(formatter(state, exception) + exception);
        }
    }
}
