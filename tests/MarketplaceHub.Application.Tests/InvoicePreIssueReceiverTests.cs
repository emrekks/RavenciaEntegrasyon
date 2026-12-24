using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The last check before issuing compares the receiver the owner approved with the order's now, as the E-Faturam request writes
// both: a change the invoice would carry is named (never with the buyer's data), a change it would not carry is no difference.
public sealed class InvoicePreIssueReceiverTests
{
    private const string Customer = "{\"customerEmail\":\"alici@example.test\"}";
    private const string Address = "{\"firstName\":\"Örnek\",\"lastName\":\"Alıcı\",\"city\":\"Ankara\",\"district\":\"Çankaya\",\"address\":\"Deneme Sokak 1\"}";

    private static string? Describe(string customer, string address) => InvoicePreIssueCheck.DescribeReceiver("EARSIVFATURA", Customer, Address, customer, address);

    [Fact]
    public void TheSameReceiver_IsNoDifference_WhateverElseTheSnapshotsHold()
    {
        Assert.Null(Describe(Customer, Address));
        Assert.Null(Describe("{\"customerEmail\":\"alici@example.test\",\"lastModified\":1}", Address.Replace("Ankara", " Ankara ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("Örnek", "Başka", "Fatura alıcısının adı onaylanandan farklı.")]
    [InlineData("Deneme Sokak 1", "Deneme Sokak 2", "Fatura alıcısının adresi onaylanandan farklı.")]
    [InlineData("Ankara", "Bursa", "Fatura alıcısının adresi onaylanandan farklı.")]
    public void AChangedField_IsNamedWithoutItsValue(string from, string to, string expected) =>
        Assert.Equal(expected, Describe(Customer, Address.Replace(from, to, StringComparison.Ordinal)));

    [Fact]
    public void AnEmailAloneAndABuyerWhoBecameACompany_AreDifferences()
    {
        Assert.Equal("Fatura alıcısının e-posta adresi onaylanandan farklı.", Describe("{\"customerEmail\":\"yeni@example.test\"}", Address));
        var company = Describe(Customer, "{\"companyName\":\"Örnek Şirket\",\"taxNumber\":\"1234567890\",\"taxOffice\":\"Deneme\",\"city\":\"Ankara\",\"district\":\"Çankaya\",\"address\":\"Deneme Sokak 1\"}");
        Assert.Equal("Fatura alıcısının türü (bireysel ya da kurumsal), adı, vergi ya da T.C. kimlik numarası, vergi dairesi onaylanandan farklı.", company);
    }
}
