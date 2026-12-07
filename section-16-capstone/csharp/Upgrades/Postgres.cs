namespace LadleLoom.Upgrades;

public sealed class Postgres : IPostgresBuild
{
    public const string NotBuilt = "Upgrade 5 (PostgreSQL) is not built yet. guide/upgrade-5-compose.md says how; " +
                                   "DESK_BUILD=reference runs the finished one.";

    public string Schema() => throw new NotImplementedException(NotBuilt);

    public string Placeholders(string sql) => throw new NotImplementedException(NotBuilt);

    public string LockSql() => throw new NotImplementedException(NotBuilt);
}
