using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-011, F1: reads a query's expression tree (as EF hands it over before compiling it) and names the roots of tenant-scoped
// entities (an entity with a TenantId property) that nothing in their own chain filters by TenantId. A root counts as filtered
// when a predicate of its chain (Where, Any, All, Count, First/Single/Last with a predicate, SkipWhile/TakeWhile) or its join key
// reads TenantId of that entity: "x.TenantId == tenant" is the one way the code filters today. A nested query (Any inside a
// Where) is a chain of its own, so a TenantId reference inside it never filters the outer chain. It reads and decides nothing else:
// the query is neither changed nor refused, and raw SQL roots are not seen (they are counted by source, not by tree).
internal static class TenantFilterAnalyzer
{
    private const string TenantIdName = "TenantId";

    private static readonly HashSet<string> PredicateMethods = new(StringComparer.Ordinal)
    {
        "Where", "Any", "All", "Count", "LongCount", "First", "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault", "SkipWhile", "TakeWhile",
    };

    private static readonly HashSet<string> JoinMethods = new(StringComparer.Ordinal) { "Join", "GroupJoin", "LeftJoin", "RightJoin" };

    private sealed class Root(IEntityType entity)
    {
        public IEntityType Entity { get; } = entity;
        public bool Filtered { get; set; }
    }

    // The SQL text of a raw SQL root (FromSql / SqlQuery); null for an ordinary entity root.
    private static string? RawSql(EntityQueryRootExpression root) =>
        root.GetType().Name == "FromSqlQueryRootExpression" ? root.GetType().GetProperty("Sql")?.GetValue(root) as string : null;

    public static bool IsTenantScoped(IEntityType entityType) => entityType.FindProperty(TenantIdName) is not null;

    public sealed record Result(int TenantScopedRoots, IReadOnlyList<string> Unfiltered);

    // How many tenant-scoped roots the query has, and the CLR names of those that no predicate or join key of their chain filters by TenantId.
    public static Result Analyze(Expression query)
    {
        var roots = new List<Root>();
        Chain(query, roots);
        return new(roots.Count, [.. roots.Where(root => !root.Filtered).Select(root => root.Entity.ClrType.Name).Order(StringComparer.Ordinal)]);
    }

    private static bool IsQueryable(Type type) => typeof(System.Collections.IEnumerable).IsAssignableFrom(type) && typeof(IQueryable).IsAssignableFrom(type);

    private static LambdaExpression? AsLambda(Expression expression) => expression switch
    {
        UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression quoted } => quoted,
        LambdaExpression lambda => lambda,
        _ => null,
    };

    // The roots that flow out of the expression as its element source, every root met on the way recorded in 'all'.
    private static List<Root> Chain(Expression expression, List<Root> all)
    {
        switch (expression)
        {
            case EntityQueryRootExpression root:
                // A raw SQL root is read by its text: it is filtered when the statement names TenantId (a statement that only
                // selects the column is taken as filtered too; raw SQL is counted by source, not judged by tree).
                var created = new Root(root.EntityType) { Filtered = RawSql(root)?.Contains(TenantIdName, StringComparison.Ordinal) == true };
                if (IsTenantScoped(root.EntityType)) all.Add(created);
                return IsTenantScoped(root.EntityType) ? [created] : [];
            case MethodCallExpression call when call.Arguments.Count > 0 && IsQueryable(call.Arguments[0].Type):
                var outer = Chain(call.Arguments[0], all);
                var result = outer;
                var inner = new List<Root>();
                var isJoin = JoinMethods.Contains(call.Method.Name);
                for (var index = 1; index < call.Arguments.Count; index++)
                {
                    var argument = call.Arguments[index];
                    if (AsLambda(argument) is { } lambda)
                    {
                        var tenantTypes = References(lambda, all);
                        // A join's outer key belongs to the outer chain and its inner key to the inner chain (argument 1).
                        if (PredicateMethods.Contains(call.Method.Name) || isJoin && index == 2) Mark(outer, tenantTypes);
                        else if (isJoin && index == 3) Mark(inner, tenantTypes);
                    }
                    else if (IsQueryable(argument.Type))
                    {
                        // A second source (join inner, Concat, Union ...): its roots join the element source.
                        var other = Chain(argument, all);
                        if (isJoin && index == 1) inner = other;
                        result = [.. result, .. other];
                    }
                    else
                    {
                        Scan(argument, all, new HashSet<Type>());
                    }
                }
                return result;
            default:
                Scan(expression, all, new HashSet<Type>());
                return [];
        }
    }

    private static void Mark(List<Root> roots, HashSet<Type> tenantTypes)
    {
        foreach (var root in roots)
            if (tenantTypes.Any(type => type.IsAssignableFrom(root.Entity.ClrType))) root.Filtered = true;
    }

    // The entity types whose TenantId the lambda reads; nested queries inside it are chains of their own.
    private static HashSet<Type> References(LambdaExpression lambda, List<Root> all)
    {
        var types = new HashSet<Type>();
        Scan(lambda.Body, all, types);
        return types;
    }

    private static void Scan(Expression expression, List<Root> all, HashSet<Type> types) => new Scanner(all, types).Visit(expression);

    private sealed class Scanner(List<Root> all, HashSet<Type> types) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Member.Name == TenantIdName && node.Expression is not null) types.Add(node.Expression.Type);
            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // EF.Property<Guid>(entity, "TenantId")
            if (node.Method.Name == "Property" && node.Method.DeclaringType?.Name == "EF" && node.Arguments is [var entity, ConstantExpression { Value: TenantIdName }])
                types.Add(entity.Type);
            if (node.Arguments.Count > 0 && IsQueryable(node.Arguments[0].Type))
            {
                // A nested query is a chain of its own: its roots are judged by its own predicates.
                Chain(node, all);
                return node;
            }
            return base.VisitMethodCall(node);
        }

        protected override Expression VisitExtension(Expression node)
        {
            if (node is EntityQueryRootExpression)
            {
                Chain(node, all);
                return node;
            }
            return base.VisitExtension(node);
        }
    }
}
