using System.Linq.Expressions;
using System.Reflection;

namespace SharpPersistence.Migrator.EfCore;

internal sealed class QueryFilterRebinder(
    ParameterExpression oldParam,
    ParameterExpression newParam,
    Type targetClrType,
    string owningEntityName) : ExpressionVisitor
{
    private int _allowDifferentMemberTypeDepth;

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

    protected override Expression VisitBinary(BinaryExpression node)
    {
        if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual)
        {
            var leftIsNull = node.Left is ConstantExpression { Value: null };
            var rightIsNull = node.Right is ConstantExpression { Value: null };
            if (leftIsNull != rightIsNull)
            {
                var nonNullSide = leftIsNull ? node.Right : node.Left;
                if (!nonNullSide.Type.IsValueType && nonNullSide.Type != typeof(string))
                {
                    Expression left;
                    Expression right;
                    _allowDifferentMemberTypeDepth++;
                    try
                    {
                        left = Visit(node.Left)!;
                        right = Visit(node.Right)!;
                    }
                    finally
                    {
                        _allowDifferentMemberTypeDepth--;
                    }

                    if (left.Type != right.Type)
                    {
                        if (leftIsNull && (!right.Type.IsValueType || Nullable.GetUnderlyingType(right.Type) is not null))
                        {
                            left = Expression.Constant(null, right.Type);
                        }
                        else if (rightIsNull && (!left.Type.IsValueType || Nullable.GetUnderlyingType(left.Type) is not null))
                        {
                            right = Expression.Constant(null, left.Type);
                        }
                    }

                    return Expression.MakeBinary(node.NodeType, left, right);
                }
            }
        }

        return base.VisitBinary(node);
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        var expr = node.Expression;
        while (expr is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } unary)
        {
            expr = unary.Operand;
        }

        if (ReferenceEquals(expr, oldParam))
        {
            return RebindMemberOnTarget(newParam, targetClrType, node, allowDifferentType: _allowDifferentMemberTypeDepth > 0);
        }

        Expression? visitedExpr;
        _allowDifferentMemberTypeDepth++;
        try
        {
            visitedExpr = Visit(node.Expression);
        }
        finally
        {
            _allowDifferentMemberTypeDepth--;
        }

        if (!ReferenceEquals(visitedExpr, node.Expression) && visitedExpr is not null)
        {
            if (node.Member.DeclaringType is null || node.Member.DeclaringType.IsAssignableFrom(visitedExpr.Type))
            {
                return node.Update(visitedExpr);
            }

            return RebindMemberOnTarget(visitedExpr, visitedExpr.Type, node, allowDifferentType: _allowDifferentMemberTypeDepth > 0);
        }

        return base.VisitMember(node);
    }

    private MemberExpression RebindMemberOnTarget(
        Expression targetExpr,
        Type targetType,
        MemberExpression original,
        bool allowDifferentType)
    {
        if (original.Member.DeclaringType is { IsInterface: true } directIface && directIface.IsAssignableFrom(targetType))
        {
            return Expression.MakeMemberAccess(Expression.Convert(targetExpr, directIface), original.Member);
        }

        var propsByName = EfCoreReflectionCache.GetInstanceProperties(targetType);
        if (propsByName.TryGetValue(original.Member.Name, out var targetProp))
        {
            if (!allowDifferentType && targetProp.PropertyType != original.Type)
            {
                throw new InvalidOperationException(
                    $"Replaced entity projection '{targetClrType.Name}' declares property '{original.Member.Name}' as '{targetProp.PropertyType.Name}', " +
                    $"which does not match '{original.Type.Name}' required by the query filter on '{owningEntityName}'.");
            }

            return Expression.Property(targetExpr, targetProp);
        }

        foreach (var iface in targetType.GetInterfaces())
        {
            var ifaceProp = iface.GetProperty(original.Member.Name, BindingFlags.Public | BindingFlags.Instance);
            if (ifaceProp is null)
            {
                continue;
            }

            if (!allowDifferentType && ifaceProp.PropertyType != original.Type)
            {
                throw new InvalidOperationException(
                    $"Replaced entity projection '{targetClrType.Name}' declares interface property '{iface.Name}.{original.Member.Name}' as '{ifaceProp.PropertyType.Name}', " +
                    $"which does not match '{original.Type.Name}' required by the query filter on '{owningEntityName}'.");
            }

            return Expression.Property(Expression.Convert(targetExpr, iface), ifaceProp);
        }

        throw new InvalidOperationException(
            $"Replaced entity projection '{targetClrType.Name}' is missing property '{original.Member.Name}' on '{targetType.Name}' required by the query filter on '{owningEntityName}'.");
    }
}
