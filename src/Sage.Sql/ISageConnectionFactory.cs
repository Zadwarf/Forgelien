using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace Sage.Sql;

/// <summary>Fournit des connexions SQL vers la base d'une société Sage (une base = une société).</summary>
public interface ISageConnectionFactory
{
    DbConnection Create();
}

public sealed class SqlServerConnectionFactory(string connectionString) : ISageConnectionFactory
{
    public DbConnection Create() => new SqlConnection(connectionString);
}
