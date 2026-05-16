using Microsoft.Data.SqlClient;

// ?? Configuration ?????????????????????????????????????????????????????????????
string connStr1  = "Server=CM9\\SQL2025;Database=TestCla;User Id=TestUser;Password=Pk2026!$;TrustServerCertificate=True;";
string connStr2  = "Server=CM9\\SQL2025;Database=TestClaOrig;User Id=TestUser;Password=Pk2026!$;TrustServerCertificate=True;";
const string DEFAULT_TABLE = "dbo.tUser";
string table = args.Length > 0 ? args[0] : DEFAULT_TABLE;
string[] KEY_COLUMNS = ["SubscriberID", "UserNum"]; // composite primary key

// ?? Log file setup ????????????????????????????????????????????????????????????
string logPath = Path.Combine(AppContext.BaseDirectory,
    $"DBCompare_{DateTime.Now:yyyyMMdd_HHmmss}.log");
using var logWriter = new StreamWriter(logPath, append: false, encoding: System.Text.Encoding.UTF8)
{
    AutoFlush = true
};

// Writes a line to both the console and the log file
void Log(string line = "")
{
    Console.WriteLine(line);
    logWriter.WriteLine(line);
}

Log($"Log file : {logPath}");
Log($"Started  : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

// ?? Counters ??????????????????????????????????????????????????????????????????
long onlyInDb1   = 0;  // [4] records in DB1 not found in DB2
long onlyInDb2   = 0;  // [5] records in DB2 not found in DB1
long nullToValue = 0;  // [1] field NULL in DB1, has value in DB2
long valueToNull = 0;  // [2] field has value in DB1, NULL in DB2
long valueDiff   = 0;  // [3] field differs (both non-null, different values)
long matchedDiff = 0;  //     matched records with at least one field difference
long identical   = 0;  //     matched records with no differences
long processed   = 0;  //     total records processed (progress indicator)

// Extract database names from the connection strings for display
static string GetDatabaseName(string connectionString)
{
    var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
    return builder.InitialCatalog;
}

string db1Name = GetDatabaseName(connStr1);
string db2Name = GetDatabaseName(connStr2);

string orderBy = string.Join(", ", KEY_COLUMNS);
string sql = $"SELECT * FROM {table} ORDER BY {orderBy}";

Console.WriteLine($"Comparing {table}  |  DB1={db1Name}  DB2={db2Name}");
logWriter.WriteLine($"Comparing {table}  |  DB1={db1Name}  DB2={db2Name}");
Console.WriteLine();

using var conn1 = new SqlConnection(connStr1);
using var conn2 = new SqlConnection(connStr2);
await conn1.OpenAsync();
await conn2.OpenAsync();

using var cmd1 = new SqlCommand(sql, conn1) { CommandTimeout = 0 };
using var cmd2 = new SqlCommand(sql, conn2) { CommandTimeout = 0 };

using var rdr1 = await cmd1.ExecuteReaderAsync();
using var rdr2 = await cmd2.ExecuteReaderAsync();

// Capture column names from DB1 schema (exclude the key column for field comparison)
var columns = Enumerable.Range(0, rdr1.FieldCount)
                        .Select(i => rdr1.GetName(i))
                        .ToArray();

int[] keyOrdinals1 = KEY_COLUMNS.Select(c => rdr1.GetOrdinal(c)).ToArray();
int[] keyOrdinals2 = KEY_COLUMNS.Select(c => rdr2.GetOrdinal(c)).ToArray();

// Seed both readers
bool has1 = await rdr1.ReadAsync();
bool has2 = await rdr2.ReadAsync();

// Helper: snapshot the current row of a reader into an object[]
object[] Snapshot(SqlDataReader r)
{
    var row = new object[r.FieldCount];
    r.GetValues(row);
    return row;
}

// Helper: build a composite key string from a snapshot
string CompositeKey(object[] row, int[] ordinals)
    => string.Join(", ", KEY_COLUMNS.Zip(ordinals, (col, ord) => $"{col}={row[ord]}"));

// Helper: build a composite key string directly from a live reader
string LiveKey(SqlDataReader r, int[] ordinals)
    => string.Join(", ", KEY_COLUMNS.Zip(ordinals, (col, ord) => $"{col}={r.GetValue(ord)}"));

// ?? Sort-merge walk ???????????????????????????????????????????????????????????
Log($"=== Comparison results : {table}  |  DB1={db1Name}  DB2={db2Name} ===");
Log();

while (has1 || has2)
{
    int cmp;
    if      (!has1) cmp =  1;   // DB1 exhausted ? DB2 has extra
    else if (!has2) cmp = -1;   // DB2 exhausted ? DB1 has extra
    else
    {
        // Compare each key column in order until a difference is found
        // Use IComparable on the actual typed value so numeric keys sort correctly
        cmp = 0;
        for (int ki = 0; ki < KEY_COLUMNS.Length && cmp == 0; ki++)
        {
            var v1 = rdr1.GetValue(keyOrdinals1[ki]);
            var v2 = rdr2.GetValue(keyOrdinals2[ki]);
            cmp = (v1 as IComparable)?.CompareTo(v2) ?? string.Compare(v1?.ToString(), v2?.ToString(), StringComparison.Ordinal);
        }
    }

    if (cmp < 0)
    {
        // Record exists in DB1 only
        Log($"  [DB1 only]  {LiveKey(rdr1, keyOrdinals1)}");
        onlyInDb1++;
        has1 = await rdr1.ReadAsync();
    }
    else if (cmp > 0)
    {
        // Record exists in DB2 only – log immediately
        Log($"  [DB2 only]  {LiveKey(rdr2, keyOrdinals2)}");
        onlyInDb2++;
        has2 = await rdr2.ReadAsync();
    }
    else
    {
        // Matching record – compare field by field
        var snap1 = Snapshot(rdr1);
        var snap2 = Snapshot(rdr2);

        var diffs = new List<string>();

        for (int i = 0; i < columns.Length; i++)
        {
            // Find same column in rdr2 (schema might differ in order)
            int ord2 = rdr2.GetOrdinal(columns[i]);

            bool isNull1 = snap1[i]    is DBNull;
            bool isNull2 = snap2[ord2] is DBNull;

            if (isNull1 && !isNull2)
            {
                diffs.Add($"    [{columns[i]}]  NULL in DB1, value in DB2: {snap2[ord2]}");
                nullToValue++;
            }
            else if (!isNull1 && isNull2)
            {
                diffs.Add($"    [{columns[i]}]  value in DB1: {snap1[i]}, NULL in DB2");
                valueToNull++;
            }
            else if (!isNull1 && !isNull2 && !snap1[i].Equals(snap2[ord2]))
            {
                diffs.Add($"    [{columns[i]}]  DB1={snap1[i]}  DB2={snap2[ord2]}");
                valueDiff++;
            }
        }

        if (diffs.Count > 0)
        {
            Log($"[DIFF]  {CompositeKey(snap1, keyOrdinals1)}");
            diffs.ForEach(Log);
            matchedDiff++;
        }
        else
        {
            Log($"[SAME]  {CompositeKey(snap1, keyOrdinals1)} – Records are the same");
            identical++;
        }

        has1 = await rdr1.ReadAsync();
        has2 = await rdr2.ReadAsync();
    }

    processed++;
    if (processed % 10_000 == 0)
        Console.Error.Write($"\r  {processed:N0} records processed...");
}

Console.Error.WriteLine();

// ?? Summary
Log();
Log("=== Summary ===");
Log($"  [1] Fields NULL in DB1, has value in DB2 : {nullToValue:N0}");
Log($"  [2] Fields NULL in DB2, has value in DB1 : {valueToNull:N0}");
Log($"  [3] Fields with different values         : {valueDiff:N0}");
Log($"  [4] Records in DB1 not found in DB2      : {onlyInDb1:N0}");
Log($"  [5] Records in DB2 not found in DB1      : {onlyInDb2:N0}");
Log($"      Matched records with differences      : {matchedDiff:N0}  (includes [1]+[2]+[3])");
Log($"      Matched records identical             : {identical:N0}");
Log($"      Total records processed               : {processed:N0}");
Log();
Log($"Finished : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
Log($"Log file : {logPath}");
