using System.Linq.Expressions;

namespace MailServer.Infrastructure;

internal static class BatchPredicate
{
    // The caller bounds the batch. Each value is captured as a scalar query parameter.
    internal static IQueryable<T> WhereAny<T>(this IQueryable<T> query, IEnumerable<string> keys,
        Func<string, Expression<Func<T, bool>>> predicate)
    {
        var parameter = Expression.Parameter(typeof(T), "row");
        var conditions = keys.Select(key =>
        {
            var item = predicate(key);
            return new Bind(item.Parameters[0], parameter).Visit(item.Body)!;
        }).ToArray();
        Expression Combine(int start, int count) => count switch
        {
            0 => Expression.Constant(false),
            1 => conditions[start],
            _ => Expression.OrElse(Combine(start, count / 2), Combine(start + count / 2, count - count / 2))
        };
        return query.Where(Expression.Lambda<Func<T, bool>>(Combine(0, conditions.Length), parameter));
    }

    private sealed class Bind(ParameterExpression source, ParameterExpression target) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == source ? target : node;
    }
}