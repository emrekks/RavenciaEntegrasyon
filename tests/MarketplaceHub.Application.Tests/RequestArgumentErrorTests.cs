using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class RequestArgumentErrorTests
{
    [Fact]
    public void OwnRequestChecksAreShownAsTheyAre()
    {
        Assert.Equal(("INVALID_REQUEST", "limit 1-200 arasında olmalıdır."), RequestArgumentError.From(new ArgumentException("limit 1-200 arasında olmalıdır.")));
        Assert.Equal(("INVALID_CURSOR", "Cursor geçersiz veya süresi dolmuş."), RequestArgumentError.From(new ArgumentException("Cursor geçersiz veya süresi dolmuş.", "cursor")));
    }

    [Theory]
    [InlineData("tags", "Etiket filtresi geçersiz.")]
    [InlineData("tagMatch", "Etiket eşleşmesi 'any' ya da 'all' olmalı.")]
    [InlineData("status", "Gönderi durumu filtresi tanınmıyor.")]
    [InlineData("codes", "En fazla 200 kod sorulabilir.")]
    [InlineData("ids", "En fazla 400 varyant hariç tutulabilir.")]
    public void NamedRequestChecksAreShownWithoutTheParameterSuffix(string parameter, string text) =>
        Assert.Equal(("INVALID_REQUEST", text), RequestArgumentError.From(new ArgumentException(text, parameter)));

    [Fact]
    public void MessagesFromDeeperCodeAreReplaced()
    {
        var (code, message) = RequestArgumentError.From(new ArgumentException("Invoice total equation is invalid.", "source"));
        Assert.Equal("INVALID_REQUEST", code);
        Assert.DoesNotContain("Invoice", message);
        Assert.DoesNotContain("value", RequestArgumentError.From(new ArgumentOutOfRangeException("value")).Message);
        // A subclass stays replaced even under a listed name: its text is the framework's.
        Assert.DoesNotContain("status", RequestArgumentError.From(new ArgumentOutOfRangeException("status")).Message);
    }
}
