using System.Data.Odbc;
using System.Diagnostics;
using AiConfig.Core.Mcp;

namespace AiConfig.Core.Sql;

public sealed record SqlTestResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string? Version { get; init; }
    public string? Database { get; init; }
    public string? CurrentUser { get; init; }
    /// <summary>Uporabnik ima DBA pravice (null = ni mogoče ugotoviti).</summary>
    public bool? IsDba { get; init; }
    public TimeSpan Duration { get; init; }
    public string ConnectionString { get; init; } = "";
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>Test povezave z istim connection stringom, kot ga sestavi mcp-sqlanywhere (connection-manager.ts).</summary>
public static class OdbcTester
{
    public const string DefaultDriver = "SQL Anywhere 17";
    public const string DefaultEngine = "ASALIN17";

    public static string BuildConnectionString(SqlDatabase db, string password, int timeoutSeconds = 10)
    {
        var parts = new List<string> { $"Driver={{{(string.IsNullOrWhiteSpace(db.Driver) ? DefaultDriver : db.Driver)}}}" };
        if (db.Host.Contains("SERVER", StringComparison.Ordinal) || db.Port == 0)
            parts.Add($"ServerName={db.Host}");
        else
        {
            parts.Add($"ENG={(string.IsNullOrWhiteSpace(db.Engine) ? DefaultEngine : db.Engine)}");
            parts.Add($"CommLinks=TCPIP{{Host={db.Host};Port={db.Port};DoBroadcast=NONE}}");
        }
        parts.Add($"DBN={db.Name}");
        parts.Add($"UID={db.User}");
        parts.Add($"PWD={password}");
        parts.Add("CHARSET=UTF-8");
        parts.Add($"ConnectionTimeout={timeoutSeconds}");
        return string.Join(";", parts);
    }

    public static string Masked(string cs) =>
        System.Text.RegularExpressions.Regex.Replace(cs, @"PWD=[^;]*", "PWD=" + SecretMask.Masked);

    public static Task<SqlTestResult> TestAsync(SqlDatabase db, string? password, int timeoutSeconds = 10) =>
        Task.Run(() => Test(db, password, timeoutSeconds));

    private static SqlTestResult Test(SqlDatabase db, string? password, int timeoutSeconds)
    {
        password ??= "";
        if (string.IsNullOrWhiteSpace(db.Host) || string.IsNullOrWhiteSpace(db.Name))
            return new SqlTestResult { Error = "Manjka strežnik ali ime baze (nedokončan vnos – MCP ga preskoči)." };
        var sw = Stopwatch.StartNew();
        var cs = BuildConnectionString(db, password, timeoutSeconds);
        try
        {
            using var conn = new OdbcConnection(cs) { ConnectionTimeout = timeoutSeconds };
            conn.Open();
            string? version, dbName, user;
            using (var cmd = new OdbcCommand("SELECT @@version, DB_NAME(), CURRENT USER", conn) { CommandTimeout = timeoutSeconds })
            using (var r = cmd.ExecuteReader())
            {
                r.Read();
                version = r.GetValue(0)?.ToString();
                dbName = r.GetValue(1)?.ToString();
                user = r.GetValue(2)?.ToString();
            }

            bool? isDba = null;
            try
            {
                using var cmd = new OdbcCommand("SELECT COUNT(*) FROM SYS.SYSUSERAUTH WHERE name = CURRENT USER AND dbaauth = 'Y'", conn) { CommandTimeout = timeoutSeconds };
                isDba = Convert.ToInt32(cmd.ExecuteScalar()) > 0;
            }
            catch (OdbcException) { /* pogled ni na voljo – pustimo neznano */ }

            var notes = new List<string>();
            if (!string.Equals(dbName, db.Name, StringComparison.OrdinalIgnoreCase))
                notes.Add($"Povezan na bazo '{dbName}', pričakovano '{db.Name}'.");
            if (db.ReadOnly && isDba == true)
                notes.Add("READ_ONLY=true, uporabnik pa ima DBA pravice – zaščito pred pisanjem izvaja samo MCP (validator), ne baza.");
            if (!db.ReadOnly)
                notes.Add("READ_ONLY=false – MCP dovoli pisanje v to bazo.");

            return new SqlTestResult
            {
                Success = true, Version = version, Database = dbName, CurrentUser = user, IsDba = isDba,
                Duration = sw.Elapsed, ConnectionString = Masked(cs), Notes = notes,
            };
        }
        catch (Exception ex) when (ex is OdbcException or InvalidOperationException or DllNotFoundException)
        {
            var msg = ex.Message;
            if (msg.Contains("IM002", StringComparison.Ordinal))
                msg = $"ODBC gonilnik '{(string.IsNullOrWhiteSpace(db.Driver) ? DefaultDriver : db.Driver)}' ni nameščen (64-bit). " + msg;
            return new SqlTestResult { Error = msg.Replace(password.Length > 0 ? password : "\0", SecretMask.Masked), Duration = sw.Elapsed, ConnectionString = Masked(cs) };
        }
    }
}
