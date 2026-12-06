namespace Sinew.Store.EntityFrameworkCore;

/// <summary>The databases the EF Core store supports, through their EF Core providers.</summary>
public enum EfCoreStoreProvider
{
    /// <summary>PostgreSQL, through <c>Npgsql.EntityFrameworkCore.PostgreSQL</c>.</summary>
    PostgreSql,

    /// <summary>SQL Server and Azure SQL, through <c>Microsoft.EntityFrameworkCore.SqlServer</c>.</summary>
    SqlServer,
}
