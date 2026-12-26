using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What the cards of one readiness read share: the category's mapping, its field list, the value mappings, the store's row. The
// check runs the send's own composer card by card, and each of those was read again for every card (22 Dec 2026: 47 statements a
// card, 577 cards on five stores). The first answer is kept for the rest of that one read, under the statement and its parameter
// values, so two reads share an answer only when the database would be asked exactly the same. Never used by a send: it reads
// everything fresh (`shared` is null there).
public sealed class PublicationSharedReads
{
    private readonly Dictionary<string, object?> answers = new(StringComparer.Ordinal);

    public async Task<TAnswer> OnceAsync<T, TAnswer>(IQueryable<T> query, string how, Func<IQueryable<T>, Task<TAnswer>> read)
    {
        var key = Key(query, how);
        if (answers.TryGetValue(key, out var known)) return (TAnswer)known!;
        var answer = await read(query);
        answers[key] = answer;
        return answer;
    }

    // The command itself, not ToQueryString: that shortens a long id list, so two families could share one answer.
    private static string Key<T>(IQueryable<T> query, string how)
    {
        using var command = query.CreateDbCommand();
        var key = new StringBuilder(how).Append('|').Append(typeof(T).FullName).Append('|').Append(command.CommandText);
        foreach (DbParameter parameter in command.Parameters)
        {
            key.Append('|').Append(parameter.ParameterName).Append('=');
            if (parameter.Value is string or not IEnumerable) Say(parameter.Value);
            else foreach (var item in (IEnumerable)parameter.Value) Say(item);
        }
        return key.ToString();

        // Each value with its length, so two lists of texts never read the same.
        void Say(object? value)
        {
            var text = value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
            key.Append(text?.Length ?? -1).Append(':').Append(text);
        }
    }
}

internal static class PublicationSharedReadExtensions
{
    public static async Task<List<T>> ToListAsync<T>(this IQueryable<T> query, PublicationSharedReads? shared, CancellationToken cancellationToken) =>
        shared is null ? await query.ToListAsync(cancellationToken) : [.. await shared.OnceAsync(query, "list", asked => asked.ToListAsync(cancellationToken))];

    public static Task<T?> SingleOrDefaultAsync<T>(this IQueryable<T> query, PublicationSharedReads? shared, CancellationToken cancellationToken) =>
        shared is null ? query.SingleOrDefaultAsync(cancellationToken) : shared.OnceAsync(query, "single", asked => asked.SingleOrDefaultAsync(cancellationToken));

    public static Task<T?> SingleOrDefaultAsync<T>(this IQueryable<T> query, Expression<Func<T, bool>> where, PublicationSharedReads? shared, CancellationToken cancellationToken) =>
        query.Where(where).SingleOrDefaultAsync(shared, cancellationToken);

    public static Task<T?> FirstOrDefaultAsync<T>(this IQueryable<T> query, PublicationSharedReads? shared, CancellationToken cancellationToken) =>
        shared is null ? query.FirstOrDefaultAsync(cancellationToken) : shared.OnceAsync(query, "first", asked => asked.FirstOrDefaultAsync(cancellationToken));

    public static Task<bool> AnyAsync<T>(this IQueryable<T> query, Expression<Func<T, bool>> where, PublicationSharedReads? shared, CancellationToken cancellationToken) =>
        shared is null ? query.AnyAsync(where, cancellationToken) : shared.OnceAsync(query.Where(where), "any", asked => asked.AnyAsync(cancellationToken));
}
