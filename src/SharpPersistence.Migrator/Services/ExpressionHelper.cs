using System.Linq.Expressions;
using System.Reflection;

namespace SharpPersistence.Migrator.Services;

internal static class ExpressionHelper
{
    public static string ExtractSinglePropertyName<T, TProp>(Expression<Func<T, TProp>> expr)
    {
        var names = ExtractFromBody(expr.Body);
        if (names.Count != 1)
        {
            throw new InvalidOperationException($"Expected a single property expression, got: {expr}");
        }

        return names[0];
    }

    public static IReadOnlyList<string> ExtractPropertyNames<T, TKey>(Expression<Func<T, TKey>> expr)
    {
        return ExtractFromBody(expr.Body);
    }

    private static IReadOnlyList<string> ExtractFromBody(Expression body)
    {
        if (body is UnaryExpression unary && unary.NodeType == ExpressionType.Convert)
        {
            body = unary.Operand;
        }

        if (body is MemberExpression member && TryExtractMemberPath(member, out var path))
        {
            return [path];
        }

        if (body is NewExpression newExpr && newExpr.Arguments.Count > 0)
        {
            var props = new List<string>(newExpr.Arguments.Count);
            foreach (var arg in newExpr.Arguments)
            {
                var unwrapped = arg is UnaryExpression u && u.NodeType == ExpressionType.Convert ? u.Operand : arg;
                if (unwrapped is not MemberExpression m || !TryExtractMemberPath(m, out var argPath))
                {
                    throw new InvalidOperationException($"Unsupported property expression argument: {arg}");
                }

                props.Add(argPath);
            }

            return props;
        }

        throw new InvalidOperationException($"Unsupported property expression: {body}");
    }

    private static bool TryExtractMemberPath(MemberExpression member, out string path)
    {
        var segments = new List<string>(2);
        Expression? current = member;

        while (current is MemberExpression m)
        {
            if (m.Member is not PropertyInfo prop)
            {
                path = string.Empty;
                return false;
            }

            segments.Add(prop.Name);
            current = m.Expression;
            if (current is UnaryExpression u && u.NodeType == ExpressionType.Convert)
            {
                current = u.Operand;
            }
        }

        if (current is not ParameterExpression || segments.Count == 0)
        {
            path = string.Empty;
            return false;
        }

        if (segments.Count == 1)
        {
            path = segments[0];
            return true;
        }

        segments.Reverse();
        path = string.Join(".", segments);
        return true;
    }
}
