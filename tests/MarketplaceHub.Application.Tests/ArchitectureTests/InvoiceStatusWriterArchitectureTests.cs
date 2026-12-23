using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 closing work (phase B, step a): an invoice's state (Status, LastErrorCode, ExternalReference and the delivery-retry counters
// DeliveryRetryAttempts, DeliveryRetryNextAt) is written through InvoiceStatusTransition. The names Status and LastErrorCode belong to
// other entities too, so this reads the compiled code instead of the source text: it finds every call of a setter of THOSE properties of
// the Invoice class in the assemblies of the product, which no variable name can hide (an assignment, `??=`, `++`, a tuple assignment, an
// object initializer all compile to one). Outside the helper it finds only the methods that build a new invoice, listed below. The
// bulk and raw ways to write them (SetProperty, the property entry's CurrentValue, UPDATE billing.invoices) are scanned in the source,
// where the entity is named on the same statement.
public sealed partial class InvoiceStatusWriterArchitectureTests
{
    private static readonly string[] Fields = ["Status", "LastErrorCode", "ExternalReference", "DeliveryRetryAttempts", "DeliveryRetryNextAt"];

    private static readonly string[] Assemblies =
        ["MarketplaceHub.Domain", "MarketplaceHub.Application", "MarketplaceHub.Infrastructure", "MarketplaceHub.Api", "MarketplaceHub.Worker"];

    // The methods that build a NEW invoice (an object initializer sets its first status): an invoice that does not exist yet has no
    // state a notice could compare. Each is `Type.Method` of the product; a new one is a review decision.
    private static readonly string[] BuildsANewInvoice = ["InvoiceDraftService.CreateDraftAsync"];

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.FieldType == typeof(OpCode)).Select(field => (OpCode)field.GetValue(null)!).ToDictionary(opCode => opCode.Value);

    private static IEnumerable<int> MethodTokens(byte[] il)
    {
        var i = 0;
        while (i < il.Length)
        {
            OpCode op;
            if (il[i] == 0xFE) { op = OpCodesByValue[(short)(0xFE00 | il[i + 1])]; i += 2; }
            else { op = OpCodesByValue[il[i]]; i++; }
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar: i += 1; break;
                case OperandType.InlineVar: i += 2; break;
                case OperandType.InlineI8 or OperandType.InlineR: i += 8; break;
                case OperandType.InlineSwitch: i += 4 + 4 * BitConverter.ToInt32(il, i); break;
                case OperandType.InlineMethod: yield return BitConverter.ToInt32(il, i); i += 4; break;
                default: i += 4; break;
            }
        }
    }

    // `Type.Method` of the code a compiled method came from: the outer type, and the method a state machine or a lambda belongs to.
    private static string Where(MethodBase method)
    {
        var type = method.DeclaringType!;
        var inner = type;
        while (type.DeclaringType is not null) type = type.DeclaringType;
        var name = method.Name;
        if (name.StartsWith('<')) name = name[1..name.IndexOf('>', StringComparison.Ordinal)];
        else if (inner.Name.StartsWith('<')) name = inner.Name[1..inner.Name.IndexOf('>', StringComparison.Ordinal)];
        return $"{type.Name}.{name}";
    }

    internal static List<string> SetterCalls(Assembly assembly)
    {
        var setters = Fields.Select(field => $"set_{field}").ToHashSet(StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        Type[] types;
        try { types = assembly.GetTypes(); }
        catch (ReflectionTypeLoadException exception) { types = [.. exception.Types.OfType<Type>()]; }
        foreach (var type in types)
            foreach (var method in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).OfType<MethodBase>())
            {
                byte[]? il;
                try { il = method.GetMethodBody()?.GetILAsByteArray(); }
                catch (Exception) { continue; }
                if (il is null) continue;
                foreach (var token in MethodTokens(il))
                {
                    MethodBase? called;
                    try
                    {
                        called = method.Module.ResolveMethod(token, type.IsGenericType ? type.GetGenericArguments() : null, method.IsGenericMethod ? method.GetGenericArguments() : null);
                    }
                    catch (Exception) { continue; }
                    if (called?.DeclaringType == typeof(Invoice) && setters.Contains(called.Name)) found.Add(Where(method));
                }
            }
        return [.. found.Order(StringComparer.Ordinal)];
    }

    [Fact]
    public void Outside_the_helper_only_the_methods_that_build_a_new_invoice_set_a_state_field()
    {
        var writers = Assemblies.SelectMany(name => SetterCalls(Assembly.Load(name))).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var outside = writers.Where(x => !x.StartsWith($"{nameof(InvoiceStatusTransition)}.", StringComparison.Ordinal)).ToList();
        Assert.True(outside.SequenceEqual(BuildsANewInvoice.Order(StringComparer.Ordinal), StringComparer.Ordinal),
            $"Code outside InvoiceStatusTransition sets an invoice's state field: {string.Join(", ", outside)}\n"
            + "Use InvoiceStatusTransition (add a method there if none fits); a method that builds a NEW invoice is added to BuildsANewInvoice.");
        // The helper is used, and the scan finds setters at all (an empty scan would pass the check above).
        Assert.Contains(writers, x => x.StartsWith($"{nameof(InvoiceStatusTransition)}.", StringComparison.Ordinal));
    }

    [GeneratedRegex(@"\bInvoices\b[^;]*?SetProperty\(\s*\w+\s*=>\s*\w+\.(?:Status|LastErrorCode|ExternalReference|DeliveryRetryAttempts|DeliveryRetryNextAt)\b", RegexOptions.Singleline)]
    private static partial Regex BulkUpdate();

    [GeneratedRegex(@"\.Property\(\s*(?:nameof\(\s*Invoice\.(?:Status|LastErrorCode|ExternalReference|DeliveryRetryAttempts|DeliveryRetryNextAt)\s*\)"
        + @"|""(?:Status|LastErrorCode|ExternalReference|DeliveryRetryAttempts|DeliveryRetryNextAt)""|\w+\s*=>\s*\w+\.(?:Status|LastErrorCode|ExternalReference|DeliveryRetryAttempts|DeliveryRetryNextAt))\s*\)\s*\.(?:CurrentValue|IsModified)\s*=")]
    private static partial Regex PropertyEntryWrite();

    [GeneratedRegex(@"UPDATE\s+billing\.invoices\b[^;]*?\bSET\b[^;]*?\\?""(?:Status|LastErrorCode|ExternalReference|DeliveryRetryAttempts|DeliveryRetryNextAt)\\?""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex RawUpdate();

    [Fact]
    public void No_bulk_property_entry_or_raw_write_of_an_invoices_state_exists()
    {
        var root = TestRepository.Root();
        var offenders = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (File: Path.GetRelativePath(root, path).Replace('\\', '/'), Code: File.ReadAllText(path)))
            .Where(x => BulkUpdate().IsMatch(x.Code) || PropertyEntryWrite().IsMatch(x.Code) || RawUpdate().IsMatch(x.Code))
            .Select(x => x.File).Order(StringComparer.Ordinal).ToList();
        Assert.True(offenders.Count == 0, $"Write an invoice's state through InvoiceStatusTransition: {string.Join(", ", offenders)}");
    }

    [Theory]
    [InlineData("await db.Invoices.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, InvoiceStatus.Failed), ct);", true)]
    [InlineData("db.Invoices.Where(x => x.Id == id).ExecuteUpdateAsync(set => set.SetProperty(x => x.DueAt, now).SetProperty(x => x.LastErrorCode, null));", true)]
    [InlineData("await db.AiUsageLogs.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status));", false)]
    [InlineData("await db.Invoices.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.DueAt, due), ct);", false)]
    public void The_bulk_update_pattern_catches_each_shape(string line, bool caught) => Assert.Equal(caught, BulkUpdate().IsMatch(line));

    [Theory]
    [InlineData("entry.Property(x => x.LastErrorCode).CurrentValue = null;", true)]
    [InlineData("entry.Property(\"Status\").IsModified = true;", true)]
    [InlineData("entry.Property(nameof(Invoice.ExternalReference)).CurrentValue = value;", true)]
    [InlineData("var modified = entry.Property(x => x.Status).IsModified;", false)]
    [InlineData("entry.Property(x => x.Version).IsModified", false)]
    public void The_property_entry_pattern_catches_each_shape(string line, bool caught) => Assert.Equal(caught, PropertyEntryWrite().IsMatch(line));

    [Theory]
    [InlineData("UPDATE billing.invoices SET \"Status\" = 'FAILED' WHERE \"Id\" = {id}", true)]
    [InlineData("update billing.invoices i set \"LastErrorCode\" = NULL from x", true)]
    [InlineData("""ExecuteSqlRawAsync("UPDATE billing.invoices SET \"Status\" = 'FAILED' WHERE \"Id\" = {0}", id);""", true)]
    [InlineData("""ExecuteSqlRawAsync("UPDATE billing.invoices SET \"DueAt\" = NULL WHERE \"Id\" = {0}", id);""", false)]
    [InlineData("UPDATE billing.invoices i SET \"OriginalInvoiceId\"=NULL FROM purge", false)]
    [InlineData("UPDATE billing.invoice_lines SET \"Status\" = 1", false)]
    public void The_raw_update_pattern_catches_each_shape(string line, bool caught) => Assert.Equal(caught, RawUpdate().IsMatch(line));
}
