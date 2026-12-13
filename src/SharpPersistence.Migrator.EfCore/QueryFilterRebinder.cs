using System.Linq.Expressions;

namespace SharpPersistence.Migrator.EfCore;

internal sealed class QueryFilterRebinder(
    ParameterExpression oldParam,
    ParameterExpression newParam,
    Type targetClrType,
    string owningEntityName) : ExpressionVisitor
{
    internal static LambdaExpression Rebind(
        LambdaExpression filter,
        Type targetClrType,
        string owningEntityName)
    {
        if (filter.Parameters.Count != 1)
        {
            return filter;
        }

        var oldParam = filter.Parameters[0];
        if (oldParam.Type == targetClrType)
        {
            return filter;
        }

        var newParam = Expression.Parameter(targetClrType, oldParam.Name);
        var rebinder = new QueryFilterRebinder(oldParam, newParam, targetClrType, owningEntityName);
        var newBody = rebinder.Visit(filter.Body)!;
        var delegateType = typeof(Func<,>).MakeGenericType(targetClrType, filter.ReturnType);
        return Expression.Lambda(delegateType, newBody, newParam);
    }

    protected override Expression VisitParameter(ParameterExpression node) =>
        ReferenceEquals(node, oldParam) ? newParam : base.VisitParameter(node);

    protected override Expression VisitMember(MemberExpression node)
    {
        var expr = node.Expression;
        while (expr is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } unary)
        {
            expr = unary.Operand;
        }

        if (ReferenceEquals(expr, oldParam))
        {
            var propsByName = EfCoreReflectionCache.GetInstanceProperties(targetClrType);
            if (!propsByName.TryGetValue(node.Member.Name, out var targetProp))
            {
                throw new InvalidOperationException(
                    $"Replaced entity projection '{targetClrType.Name}' is missing property '{node.Member.Name}' required by the query filter on '{owningEntityName}'.");
            }

            if (targetProp.PropertyType != node.Type)
            {
                throw new InvalidOperationException(
                    $"Replaced entity projection '{targetClrType.Name}' declares property '{node.Member.Name}' as '{targetProp.PropertyType.Name}', " +
                    $"which does not match '{node.Type.Name}' required by the query filter on '{owningEntityName}'.");
            }

            return Expression.Property(newParam, targetProp);
        }

        return base.VisitMember(node);
    }
}
