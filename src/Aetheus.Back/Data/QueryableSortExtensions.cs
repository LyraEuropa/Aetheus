// SPDX-License-Identifier: EUPL-1.2
using System.Linq.Expressions;
using System.Reflection;

namespace Aetheus.Back.Data;

/// <summary>Applies a grid's sort key to a query.
/// <para>Server-paged grids have to sort server-side: ordering the loaded page instead orders 25 rows
/// and presents it as the order of the whole set, which is an affordance that looks like it works
/// while telling the reader something false.</para></summary>
public static class QueryableSortExtensions
{
    /// <summary>Orders by the named public property, falling back to <paramref name="fallback"/> when
    /// the name is missing, unknown, or not a readable property of <typeparamref name="T"/>.
    /// <para>The name never reaches SQL as text: it is resolved against the CLR type and the ordering
    /// is built as a typed expression, so an unknown or hostile key can only miss the lookup and land
    /// on the fallback. Matching is case-insensitive because grids send the column's property name as
    /// declared, which does not always match the entity's casing.</para></summary>
    public static IQueryable<T> OrderByProperty<T, TFallback>(
        this IQueryable<T> query,
        string? sortBy,
        bool descending,
        Expression<Func<T, TFallback>> fallback,
        bool fallbackDescending = true)
    {
        var property = ResolveProperty<T>(sortBy);
        if (property is null)
        {
            // The direction is dropped along with the key. Honouring it on its own would let an
            // unrecognised column silently reverse the list, which reads as a sort nobody asked for.
            return fallbackDescending ? query.OrderByDescending(fallback) : query.OrderBy(fallback);
        }

        return query.OrderByResolved(property, descending);
    }

    /// <summary>Same resolution, for a query whose default order is composite (several keys, or keys
    /// that encode a rule such as pinning drafts below published rows). Collapsing such an order into a
    /// single fallback key would quietly lose the rule, so the caller supplies the whole default order
    /// and it is used untouched whenever no usable sort key was requested.</summary>
    public static IQueryable<T> OrderByProperty<T>(
        this IQueryable<T> query,
        string? sortBy,
        bool descending,
        Func<IQueryable<T>, IOrderedQueryable<T>> defaultOrder)
    {
        var property = ResolveProperty<T>(sortBy);
        return property is null ? defaultOrder(query) : query.OrderByResolved(property, descending);
    }

    /// <summary>Appends <paramref name="key"/> as the last sort key of an ordered query. A page cut from an
    /// order with ties (a status, a version) is not stable: the same row can close one page and open the next,
    /// or never appear. The row's unique key as the last key makes the order total; an ordering already
    /// present with that key is not repeated by the provider.</summary>
    public static IOrderedQueryable<T> ThenByKey<T, TKey>(
        this IQueryable<T> ordered, Expression<Func<T, TKey>> key, bool descending = false)
    {
        if (ordered is not IOrderedQueryable<T> sorted)
            throw new InvalidOperationException("The query has no ordering to complete.");
        return descending ? sorted.ThenByDescending(key) : sorted.ThenBy(key);
    }

    /// <summary>
    /// Puts <paramref name="groupKey"/> before the order of an already ordered query: the query's own
    /// order (the reader's sort, its tie-breaks) applies inside each group. A grid grouped on a column
    /// draws the groups of the page it holds, so a server-paged grid needs whole groups in a row across
    /// its pages (O-11, lists grouped by project). <paramref name="hasGroup"/>, when given, comes
    /// first and puts the rows without a group (false) ahead, as the grid orders its empty group first.
    /// <para>Only the first ordering of the query's own chain is rewritten into a <c>ThenBy</c>; the
    /// lambdas inside it (includes, sub-queries) are left alone.</para>
    /// </summary>
    public static IQueryable<T> GroupFirstBy<T, TKey>(
        this IQueryable<T> ordered, Expression<Func<T, TKey>> groupKey, Expression<Func<T, bool>>? hasGroup = null)
    {
        var expression = PrependOrder(ordered.Expression, typeof(T), groupKey, hasGroup);
        return ordered.Provider.CreateQuery<T>(expression);
    }

    private static Expression PrependOrder(Expression expression, Type itemType, LambdaExpression groupKey, LambdaExpression? hasGroup)
    {
        if (expression is not MethodCallExpression call || call.Method.DeclaringType != typeof(Queryable))
            throw new InvalidOperationException("The query has no ordering to put the groups before.");

        var name = call.Method.Name;
        if (name is nameof(Queryable.ThenBy) or nameof(Queryable.ThenByDescending))
        {
            return call.Update(null, [PrependOrder(call.Arguments[0], itemType, groupKey, hasGroup), call.Arguments[1]]);
        }

        if (name is not (nameof(Queryable.OrderBy) or nameof(Queryable.OrderByDescending)) || call.Arguments.Count != 2)
            throw new InvalidOperationException("The query has no ordering to put the groups before.");

        Expression source = call.Arguments[0];
        var first = true;
        foreach (var key in hasGroup is null ? [groupKey] : new[] { hasGroup, groupKey })
        {
            source = Expression.Call(typeof(Queryable), first ? nameof(Queryable.OrderBy) : nameof(Queryable.ThenBy),
                [itemType, key.ReturnType], source, Expression.Quote(key));
            first = false;
        }

        var then = name == nameof(Queryable.OrderBy) ? nameof(Queryable.ThenBy) : nameof(Queryable.ThenByDescending);
        return Expression.Call(typeof(Queryable), then, call.Method.GetGenericArguments(), source, call.Arguments[1]);
    }

    private static IQueryable<T> OrderByResolved<T>(this IQueryable<T> query, PropertyInfo property, bool descending)
    {
        var parameter = Expression.Parameter(typeof(T), "row");
        var selector = Expression.Lambda(Expression.Property(parameter, property), parameter);

        var call = Expression.Call(
            typeof(Queryable),
            descending ? nameof(Queryable.OrderByDescending) : nameof(Queryable.OrderBy),
            [typeof(T), property.PropertyType],
            query.Expression,
            Expression.Quote(selector));

        return query.Provider.CreateQuery<T>(call);
    }

    private static PropertyInfo? ResolveProperty<T>(string? sortBy)
    {
        if (string.IsNullOrWhiteSpace(sortBy)) return null;

        var property = typeof(T).GetProperty(
            sortBy,
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

        // Only readable scalar-ish properties: ordering by a collection navigation is not something a
        // provider can translate, and letting it through would turn a stray key into a runtime failure
        // on a page that was merely sorted.
        if (property is null || !property.CanRead) return null;
        if (property.PropertyType != typeof(string)
            && typeof(System.Collections.IEnumerable).IsAssignableFrom(property.PropertyType))
        {
            return null;
        }

        return property;
    }
}
