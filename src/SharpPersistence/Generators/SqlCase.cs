using System.Text;

namespace SharpPersistence.Generators;

/// <summary>
/// CASE expression started; at least one WHEN branch is required.
/// </summary>
[Obsolete("Use SharpPersistence.SqlCheckConstraintBuilder instead.")]
public interface IInitializedSqlCase
{
    /// <summary>
    /// Adds a <c>WHEN ... THEN ...</c> branch.
    /// </summary>
    IBuildableSqlCase When(string condition, string then);
}

/// <summary>
/// CASE expression with at least one branch; may add more WHEN branches or terminate.
/// </summary>
[Obsolete("Use SharpPersistence.SqlCheckConstraintBuilder instead.")]
public interface IBuildableSqlCase
{
    /// <summary>
    /// Adds a <c>WHEN ... THEN ...</c> branch.
    /// </summary>
    IBuildableSqlCase When(string condition, string then);

    /// <summary>
    /// Completes the CASE expression without an ELSE branch.
    /// </summary>
    string End();

    /// <summary>
    /// Completes the CASE expression with an ELSE branch.
    /// </summary>
    string EndWithElse(string elseExpression);

    /// <summary>
    /// Completes the CASE expression with a boolean ELSE branch.
    /// </summary>
    string EndWithElse(bool elseExpression);
}

#pragma warning disable CS0618
internal sealed class SqlCaseBuilder : IInitializedSqlCase, IBuildableSqlCase
{
    private readonly (string condition, string then)[] _branches;

    internal SqlCaseBuilder() : this([])
    {
    }

    private SqlCaseBuilder((string condition, string then)[] branches) => _branches = branches;

    public IBuildableSqlCase When(string condition, string then)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentNullException.ThrowIfNull(then);
        var next = new (string condition, string then)[_branches.Length + 1];
        Array.Copy(_branches, next, _branches.Length);
        next[^1] = (condition, then);
        return new SqlCaseBuilder(next);
    }

    public string End() => BuildSql(elseExpression: null);

    public string EndWithElse(string elseExpression)
    {
        ArgumentNullException.ThrowIfNull(elseExpression);
        return BuildSql(elseExpression);
    }

    public string EndWithElse(bool elseExpression) =>
        EndWithElse(elseExpression
            ? bool.TrueString.ToUpperInvariant()
            : bool.FalseString.ToUpperInvariant());

    private string BuildSql(string? elseExpression)
    {
        var sb = new StringBuilder("CASE");

        foreach (var (condition, then) in _branches)
        {
            sb.Append(" WHEN ");
            sb.Append(condition);
            sb.Append(" THEN ");
            sb.Append(then);
        }

        if (elseExpression is not null)
        {
            sb.Append(" ELSE ");
            sb.Append(elseExpression);
        }

        sb.Append(" END");
        return sb.ToString();
    }
}
#pragma warning restore CS0618
