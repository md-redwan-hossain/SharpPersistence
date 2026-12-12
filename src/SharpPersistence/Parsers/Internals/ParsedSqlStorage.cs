using System.Collections;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using SharpPersistence.Abstractions;
using SharpPersistence.Abstractions.ValueObjects;

namespace SharpPersistence.Parsers.Internals;

internal sealed class ParsedSqlStorage : IParsedSqlStorage
{
    private readonly Dictionary<string, string> _sqlStatements = new(StringComparer.OrdinalIgnoreCase);
    private FrozenDictionary<string, string>? _frozen;

    public string this[string uniqueTag]
    {
        get
        {
            ArgumentNullException.ThrowIfNull(uniqueTag);

            if (TryLookup(uniqueTag, out var sqlStatement))
            {
                return sqlStatement;
            }

            throw new InvalidOperationException($"The given tag '{uniqueTag}' is not present in the collection.");
        }
    }

    public bool TryGetParsedSql(string uniqueTag, out string? sql)
    {
        ArgumentNullException.ThrowIfNull(uniqueTag);
        return TryLookup(uniqueTag, out sql);
    }

    internal bool TryAdd(string uniqueTag, string sqlStatement)
    {
        if (_frozen is not null)
        {
            throw new InvalidOperationException("Cannot add SQL statements after storage has been frozen.");
        }

        return _sqlStatements.TryAdd(uniqueTag, sqlStatement);
    }

    internal void Freeze()
    {
        _frozen = _sqlStatements.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        _sqlStatements.Clear();
        _sqlStatements.TrimExcess();
    }

    private bool TryLookup(string uniqueTag, [NotNullWhen(true)] out string? sql) =>
        _frozen is not null
            ? _frozen.TryGetValue(uniqueTag, out sql)
            : _sqlStatements.TryGetValue(uniqueTag, out sql);

    public IEnumerator<ParsedSql> GetEnumerator()
    {
        if (_frozen is not null)
        {
            foreach (var keyValuePair in _frozen)
            {
                yield return new ParsedSql { Name = keyValuePair.Key, SqlBody = keyValuePair.Value };
            }

            yield break;
        }

        foreach (var keyValuePair in _sqlStatements)
        {
            yield return new ParsedSql { Name = keyValuePair.Key, SqlBody = keyValuePair.Value };
        }
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public override string ToString()
    {
        var estimatedLength = 0;
        if (_frozen is not null)
        {
            foreach (var kvp in _frozen)
            {
                estimatedLength += kvp.Key.Length + kvp.Value.Length + 16;
            }
        }
        else
        {
            foreach (var kvp in _sqlStatements)
            {
                estimatedLength += kvp.Key.Length + kvp.Value.Length + 16;
            }
        }

        var sb = new StringBuilder(estimatedLength);
        foreach (var tagModel in this)
        {
            sb.Append(tagModel.ToString());
        }

        return sb.ToString();
    }

}