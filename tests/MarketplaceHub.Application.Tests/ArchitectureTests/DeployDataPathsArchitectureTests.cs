using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// The deploy's `migrate` command runs C# data repairs after the EF migrations (DatabaseMigrator). fast-deploy.sh rehearses a deploy
// against a restored backup when a migration OR one of those repairs changed, and reads which files the repairs are from
// DatabaseMigrator.paths.txt. This test works the list out from the compiled code, so it cannot go stale: from DatabaseMigrator it
// follows every call (async bodies, lambdas and overrides included) through the product's assemblies and asks the debug symbols which
// file each method was compiled from. A repair added to the migrator, or a helper a repair starts to use, fails here until its file is
// listed. Not seen: a constant (the compiler copies its value) and SQL text kept outside a method.
public sealed class DeployDataPathsArchitectureTests
{
    internal const string ListPath = "src/MarketplaceHub.Infrastructure/Persistence/DatabaseMigrator.paths.txt";
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.FieldType == typeof(OpCode)).Select(field => (OpCode)field.GetValue(null)!).ToDictionary(opCode => opCode.Value);

    private static bool IsProduct(Type? type) => type?.Assembly.GetName().Name?.StartsWith("MarketplaceHub.", StringComparison.Ordinal) == true
        && type.Assembly != typeof(DeployDataPathsArchitectureTests).Assembly;

    [Fact]
    public void Every_source_file_the_migrate_command_runs_is_in_the_list_the_deploy_reads()
    {
        var reached = SourceFiles(Reachable(typeof(DatabaseMigrator)));
        var listed = File.ReadAllLines(Path.Combine(TestRepository.Root(), ListPath)).Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#')).ToList();
        // The scan sees the repairs at all (an empty one would pass the comparison with an empty list).
        Assert.Contains("src/MarketplaceHub.Infrastructure/Persistence/ReturnCardColumns.cs", reached);
        Assert.Contains("src/MarketplaceHub.Infrastructure/Persistence/ProductModelValues.cs", reached);
        var missing = reached.Except(listed, StringComparer.Ordinal).ToList();
        var extra = listed.Except(reached, StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0 && extra.Count == 0,
            $"{ListPath} is not what the migrate command runs.\nAdd:\n{string.Join('\n', missing)}\nRemove:\n{string.Join('\n', extra)}");
    }

    // Every product method the type's methods call, directly or not.
    internal static HashSet<MethodBase> Reachable(Type start)
    {
        var seen = new HashSet<MethodBase>();
        var open = new Queue<MethodBase>(start.GetMembers(Declared).OfType<MethodBase>());
        while (open.TryDequeue(out var method))
        {
            if (!IsProduct(method.DeclaringType) || !seen.Add(method)) continue;
            // An async or iterator method's body is the MoveNext of the class the compiler made for it.
            if (method.GetCustomAttribute<StateMachineAttribute>() is { } machine)
                foreach (var body in machine.StateMachineType.GetMembers(Declared).OfType<MethodBase>()) open.Enqueue(body);
            foreach (var called in Calls(method))
            {
                open.Enqueue(called);
                if (called is MethodInfo { IsVirtual: true, IsFinal: false } overridable && IsProduct(overridable.DeclaringType))
                    foreach (var implementation in Implementations(overridable)) open.Enqueue(implementation);
            }
        }
        return seen;
    }

    private static IEnumerable<MethodBase> Implementations(MethodInfo called)
    {
        var declaring = called.DeclaringType!;
        foreach (var type in declaring.Assembly.GetTypes().Where(type => type != declaring && declaring.IsAssignableFrom(type) && !type.IsInterface))
            foreach (var method in type.GetMethods(Declared).Where(method => method.IsVirtual && method.Name == called.Name)) yield return method;
    }

    private static IEnumerable<MethodBase> Calls(MethodBase method)
    {
        if (method.GetMethodBody()?.GetILAsByteArray() is not { } il) yield break;
        var typeArguments = method.DeclaringType!.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        for (var i = 0; i < il.Length;)
        {
            var two = il[i] == 0xFE;
            var op = OpCodesByValue[two ? (short)(0xFE00 | il[i + 1]) : il[i]];
            i += two ? 2 : 1;
            if (op.OperandType == OperandType.InlineMethod)
            {
                var called = method.Module.ResolveMethod(BitConverter.ToInt32(il, i), typeArguments, methodArguments)!;
                yield return called is MethodInfo { IsGenericMethod: true } generic ? generic.GetGenericMethodDefinition() : called;
            }
            i += op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, i),
                _ => 4
            };
        }
    }

    // The repository paths of the files the methods were compiled from, from each assembly's portable PDB.
    internal static List<string> SourceFiles(IEnumerable<MethodBase> methods)
    {
        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var assembly in methods.GroupBy(method => method.Module.Assembly))
        {
            using var stream = File.OpenRead(Path.ChangeExtension(assembly.Key.Location, ".pdb"));
            using var provider = MetadataReaderProvider.FromPortablePdbStream(stream);
            var symbols = provider.GetMetadataReader();
            foreach (var method in assembly)
            {
                var information = symbols.GetMethodDebugInformation((MethodDefinitionHandle)MetadataTokens.Handle(method.MetadataToken));
                // A compiler-made member (a record's Equals, an auto property) has no line of its own.
                if (information.Document.IsNil) continue;
                var path = symbols.GetString(symbols.GetDocument(information.Document).Name).Replace('\\', '/');
                var source = path.LastIndexOf("/src/MarketplaceHub.", StringComparison.Ordinal);
                if (source >= 0 && !path.Contains("/obj/", StringComparison.Ordinal)) files.Add(path[(source + 1)..]);
            }
        }
        return [.. files];
    }
}
