using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// The deploy's `migrate` command runs C# data repairs after the EF migrations (DatabaseMigrator). fast-deploy.sh rehearses a deploy
// against a restored backup when a migration OR one of those repairs changed, and reads which files the repairs are from
// DatabaseMigrator.paths.txt. This test works the list out from the compiled code, so it cannot go stale: from DatabaseMigrator it
// follows every call (async bodies, lambdas, overrides and interface implementations in any product assembly included) through the product's assemblies and asks the debug symbols which
// file each method was compiled from. A static field's initialiser runs with its type and is followed the same way; a constant leaves
// no trace in the compiled code, so the constants a reached method's source lines name are looked up and their files added. A repair
// added to the migrator, or a helper or constant a repair starts to use, fails here until its file is listed.
// Not followed: calls declared on framework types (Entity Framework's own code). The two that would lead back into the product are
// the save hooks, which no repair reaches (checked below: they write by ExecuteUpdate and SQL), and the model configuration
// (AppDbContext.OnModelCreating's Configure* methods), where a change of table or column carries a migration; one that only
// changes how a value is converted is NOT seen. Nor are enum members, reflection and database functions the SQL calls.
public sealed class DeployDataPathsArchitectureTests
{
    internal const string ListPath = "src/MarketplaceHub.Infrastructure/Persistence/DatabaseMigrator.paths.txt";
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.FieldType == typeof(OpCode)).Select(field => (OpCode)field.GetValue(null)!).ToDictionary(opCode => opCode.Value);

    private static readonly Assembly[] Product = [typeof(MarketplaceHub.Domain.Tenant).Assembly, typeof(InvoiceIssuePolicy).Assembly, typeof(DatabaseMigrator).Assembly,
        typeof(MarketplaceHub.Api.Operations.PurgedFileRetentionService).Assembly, typeof(MarketplaceHub.Worker.SchedulerLeadership).Assembly];

    [Fact]
    public void Every_source_file_the_migrate_command_runs_is_in_the_list_the_deploy_reads()
    {
        var methods = Reachable(typeof(DatabaseMigrator));
        var reached = SourceFiles(methods).Union(ConstantFiles(methods), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var listed = File.ReadAllLines(Path.Combine(TestRepository.Root(), ListPath)).Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#')).ToList();
        // The scan sees the repairs at all (an empty one would pass the comparison with an empty list).
        Assert.Contains("src/MarketplaceHub.Infrastructure/Persistence/ReturnCardColumns.cs", reached);
        Assert.Contains("src/MarketplaceHub.Infrastructure/Persistence/ProductModelValues.cs", reached);
        // A constant that decides which rows a repair writes.
        Assert.Contains("src/MarketplaceHub.Infrastructure/Persistence/ModelMirror.cs", reached);
        var missing = reached.Except(listed, StringComparer.Ordinal).ToList();
        var extra = listed.Except(reached, StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0 && extra.Count == 0,
            $"{ListPath} is not what the migrate command runs.\nAdd:\n{string.Join('\n', missing)}\nRemove:\n{string.Join('\n', extra)}");
    }

    [Fact]
    public void No_repair_saves_through_the_change_tracker_whose_save_hooks_the_list_does_not_follow() =>
        Assert.Empty(Reachable(typeof(DatabaseMigrator)).Where(method => method.DeclaringType != typeof(AppDbContext))
            .Where(method => Calls(method).Any(called => called.Name.StartsWith("SaveChanges", StringComparison.Ordinal)))
            .Select(method => $"{method.DeclaringType!.FullName}.{method.Name}"));

    // The scan itself: a call through an interface of one assembly reaches the class of another that implements it, by its own
    // name, explicitly or through a base class, and an abstract class's method reaches the override there.
    [Fact]
    public void A_call_through_an_interface_or_a_base_class_reaches_the_implementations_of_other_assemblies()
    {
        var reached = Reachable(typeof(FixtureCaller), typeof(FixtureCaller).Assembly);
        Assert.Contains(reached, method => method.DeclaringType == typeof(FixtureExplicit) && method.Name.EndsWith(".RunAsync", StringComparison.Ordinal));
        Assert.Contains(reached, method => method.DeclaringType == typeof(FixtureBase) && method.Name == nameof(FixtureBase.RunAsync));
        Assert.Contains(reached, method => Calls(method).Any(called => called.Name == nameof(AppDbContext.SaveChanges)));
        Assert.Contains(reached, method => method.DeclaringType == typeof(FixtureStorage) && method.Name == nameof(Stream.Flush));
    }

    private static class FixtureCaller
    {
        public static Task<JobExecutionResult> Run(IConnectionTestInlineRunner runner) => runner.RunAsync(Guid.Empty, Guid.Empty, "", true, "", CancellationToken.None);
        public static void Close(FixtureStream stream) => stream.Flush();
    }

    private abstract class FixtureStream { public abstract void Flush(); }
    private sealed class FixtureStorage : FixtureStream { public override void Flush() { } }

    private sealed class FixtureExplicit(AppDbContext db) : IConnectionTestInlineRunner
    {
        Task<JobExecutionResult> IConnectionTestInlineRunner.RunAsync(Guid tenantId, Guid connectionId, string jobType, bool marketplace, string correlationId, CancellationToken cancellationToken)
        {
            db.SaveChanges();
            return Task.FromResult(JobExecutionResult.Success());
        }
    }

    // Does not name the interface; the class made from it does.
    private abstract class FixtureBase
    {
        public Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string jobType, bool marketplace, string correlationId, CancellationToken cancellationToken) => Task.FromResult(JobExecutionResult.Success());
    }

    private sealed class FixtureInherited : FixtureBase, IConnectionTestInlineRunner;

    // Every product method the type's methods call, directly or not (also: further assemblies to treat as the product's).
    internal static HashSet<MethodBase> Reachable(Type start, params Assembly[] also)
    {
        Assembly[] assemblies = [.. Product, .. also];
        var types = assemblies.SelectMany(assembly => assembly.GetTypes()).Where(type => !type.IsInterface).ToList();
        bool IsProduct(Type? type) => type is not null && assemblies.Contains(type.Assembly);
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
                    foreach (var implementation in Implementations(overridable, types)) open.Enqueue(implementation);
            }
        }
        return seen;
    }

    private static IEnumerable<MethodBase> Implementations(MethodInfo called, IReadOnlyCollection<Type> types)
    {
        var declaring = called.DeclaringType!;
        // A generic type is matched by its definition, whatever it is made of.
        var definition = declaring.IsGenericType ? declaring.GetGenericTypeDefinition() : declaring;
        bool IsDeclaring(Type type) => (type.IsGenericType ? type.GetGenericTypeDefinition() : type) == definition;
        if (!declaring.IsInterface)
        {
            foreach (var type in types.Where(type => !IsDeclaring(type) && Bases(type).Any(IsDeclaring)))
                foreach (var method in type.GetMethods(Declared).Where(method => method.IsVirtual && method.Name == called.Name)) yield return method;
            yield break;
        }
        // The map names the method that runs whatever it is called (an explicit implementation) and wherever it stands (a base class).
        foreach (var type in types)
            foreach (var implemented in type.GetInterfaces().Where(IsDeclaring))
            {
                var map = type.GetInterfaceMap(implemented);
                for (var i = 0; i < map.InterfaceMethods.Length; i++)
                    if (map.InterfaceMethods[i].HasSameMetadataDefinitionAs(called) && map.TargetMethods[i] is { } target) yield return target;
            }
    }

    private static IEnumerable<Type> Bases(Type type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType) yield return current;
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
            // A static field: its type's initialiser ran.
            else if (op.OperandType == OperandType.InlineField && method.Module.ResolveField(BitConverter.ToInt32(il, i), typeArguments, methodArguments) is { IsStatic: true } field
                && field.DeclaringType!.TypeInitializer is { } initializer)
                yield return initializer;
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

    // The repository paths of the files the methods were compiled from.
    private static List<string> SourceFiles(IEnumerable<MethodBase> methods) => [.. SourceLines(methods).Select(line => line.File).Distinct().Order(StringComparer.Ordinal)];

    // The source lines the methods were compiled from, from each assembly's portable PDB. A compiler-made member (a record's Equals, an
    // auto property) has none.
    private static HashSet<(MethodBase Method, string File, int Line)> SourceLines(IEnumerable<MethodBase> methods)
    {
        var lines = new HashSet<(MethodBase, string, int)>();
        foreach (var assembly in methods.GroupBy(method => method.Module.Assembly))
        {
            using var stream = File.OpenRead(Path.ChangeExtension(assembly.Key.Location, ".pdb"));
            using var provider = MetadataReaderProvider.FromPortablePdbStream(stream);
            var symbols = provider.GetMetadataReader();
            foreach (var method in assembly)
                foreach (var point in symbols.GetMethodDebugInformation((MethodDefinitionHandle)MetadataTokens.Handle(method.MetadataToken)).GetSequencePoints().Where(point => !point.IsHidden))
                {
                    var path = symbols.GetString(symbols.GetDocument(point.Document).Name).Replace('\\', '/');
                    var source = path.LastIndexOf("/src/MarketplaceHub.", StringComparison.Ordinal);
                    if (source < 0 || path.Contains("/obj/", StringComparison.Ordinal)) continue;
                    for (var line = point.StartLine; line <= point.EndLine; line++) lines.Add((method, path[(source + 1)..], line));
                }
        }
        return lines;
    }

    // The files of the product constants the methods' source lines name (Type.Name, or Name inside the type), and of those the
    // constants are made of.
    private static List<string> ConstantFiles(IReadOnlyCollection<MethodBase> methods)
    {
        var root = TestRepository.Root();
        var sources = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).Where(path => !path.Contains("/obj/", StringComparison.Ordinal) && !path.Contains("/bin/", StringComparison.Ordinal))
            .ToDictionary(path => path, path => File.ReadAllLines(Path.Combine(root, path)), StringComparer.Ordinal);
        var constants = methods.Select(method => method.Module.Assembly).Distinct().SelectMany(assembly => assembly.GetTypes()).Where(type => !type.IsEnum)
            .SelectMany(type => type.GetFields(Declared).Where(field => field.IsLiteral)).ToLookup(field => field.Name, StringComparer.Ordinal);
        var files = new SortedSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<FieldInfo>();
        var open = new Queue<(string Text, Type? Inside)>(SourceLines(methods).Select(line => (sources[line.File][line.Line - 1], line.Method.DeclaringType)));
        while (open.TryDequeue(out var text))
            foreach (var name in Regex.Matches(text.Text, @"(?:\b(\w+)\.)?\b([A-Za-z_]\w*)\b").Cast<Match>())
                foreach (var constant in constants[name.Groups[2].Value].Where(field => name.Groups[1].Success ? field.DeclaringType!.Name == name.Groups[1].Value : Enclosing(text.Inside).Contains(field.DeclaringType)))
                {
                    if (!seen.Add(constant)) continue;
                    foreach (var (path, lines) in sources.Where(source => source.Value.Any(line => Regex.IsMatch(line, $@"\b(class|struct|record|interface)\s+{constant.DeclaringType!.Name}\b"))))
                        foreach (var line in lines.Where(line => Regex.IsMatch(line, $@"\bconst\s+\S+\s+{constant.Name}\s*=")))
                        {
                            files.Add(path);
                            open.Enqueue((line[(line.IndexOf('=') + 1)..], constant.DeclaringType));
                        }
                }
        return [.. files];
    }

    private static IEnumerable<Type?> Enclosing(Type? type)
    {
        for (; type is not null; type = type.DeclaringType) yield return type;
    }
}
