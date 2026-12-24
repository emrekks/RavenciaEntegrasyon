using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The mask the idempotency middleware takes, for tests whose connections hold no saved keys (nothing to mask).
internal static class IdempotencyAnswerMask
{
    public static readonly JobErrorMask None = new(new EphemeralDataProtectionProvider(), NullLogger<JobErrorMask>.Instance);
}

// 72-2: which stored answers can quote a connection's keys, and whose.
public sealed class IdempotentAnswerSecretsTests
{
    [Fact]
    public void A_refusal_and_a_failed_runs_result_may_quote_a_key_a_plain_success_does_not()
    {
        Assert.True(IdempotentAnswerSecrets.MayQuote(422, "{}"));
        Assert.True(IdempotentAnswerSecrets.MayQuote(200, """{"kind":"Blocked","errorSummary":"ret"}"""));
        // Fatura Kes answers 200 with each invoice's outcome; a refused one carries the provider's words in its message.
        Assert.True(IdempotentAnswerSecrets.MayQuote(200, """{"items":[{"status":"FAILED","message":"ret","errorCode":"EFATURAM_VALIDATION"}]}"""));
        Assert.False(IdempotentAnswerSecrets.MayQuote(200, """{"items":[{"status":"COMPLETED","message":"kesildi","errorCode":null}]}"""));
        Assert.False(IdempotentAnswerSecrets.MayQuote(200, """{"kind":"Success","errorSummary":null}"""));
        Assert.False(IdempotentAnswerSecrets.MayQuote(201, """{"displayName":"Mağaza"}"""));
    }

    [Fact]
    public void The_request_names_its_connection_and_a_credential_save_its_typed_keys()
    {
        var id = Guid.NewGuid();
        var body = """{"apiKey":"anahtar-1","apiSecret":"sir-2"}"""u8.ToArray();
        var (connection, typed) = IdempotentAnswerSecrets.Of($"/api/v1/connections/{id}/credential", body);
        Assert.Equal((id, "anahtar-1", "sir-2"), (connection, typed!.ApiKey, typed.ApiSecret));
        Assert.Equal((id, null), IdempotentAnswerSecrets.Of($"/api/v1/connections/{id}/test-jobs", body));
        Assert.Equal((id, null), IdempotentAnswerSecrets.Of($"/api/v1/connections/{id}/credential", "{"u8.ToArray()));
        Assert.Equal((null, null), IdempotentAnswerSecrets.Of($"/api/v1/orders/{id}/process", body));
    }
}
