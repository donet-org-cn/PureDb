using System.Globalization;
using System.Text;
using System.Text.Json;
using PureDb;

const string usage = """
    puredb info|tables <file.dbx> [--format table|json|csv]
    puredb schema <file.dbx> <table> [--format table|json|csv]
    puredb query <file.dbx> <SQL|-> [--readonly] [--limit 100] [--format table|json|csv]
    Offline, unencrypted native SQL files only. Use - to read one SELECT from stdin.
    """;
Console.OutputEncoding = new UTF8Encoding(false);
Console.InputEncoding = new UTF8Encoding(false);
if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(usage);
    return 0;
}
if (args.Length < 2 || args[0] is not ("info" or "tables" or "schema" or "query"))
    return Error(2, usage);
string operation = args[0], format = "table";
int limit = 100;
int start = operation is "schema" or "query" ? 3 : 2;
if (args.Length < start)
    return Error(2, usage);
for (int i = start; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--readonly":
            break;
        case "--format" when i + 1 < args.Length && args[i + 1] is "table" or "json" or "csv":
            format = args[++i];
            break;
        case "--limit" when operation == "query" && i + 1 < args.Length && int.TryParse(args[i + 1], out int n) && n is >= 1 and <= 100000:
            limit = n;
            i++;
            break;
        default:
            return Error(2, usage);
    }
}

try
{
    // Only the engine's SELECT AST may enter the execution path. Reject batches before touching the file.
    Select? query = null;
    if (operation == "query")
    {
        string sql = args[2] == "-" ? Console.In.ReadToEnd() : args[2];
        if (new SqlParser(sql).Parse() is not [Select statement])
            return Error(4, "Expected exactly one read-only SELECT.");
        if (statement.Limit is not null)
        {
            if (statement.Limit is not { Op: "literal", Value: long requested } || requested < 0)
                return Error(4, "Use a non-negative integer literal for LIMIT.");
            limit = (int)Math.Min(limit, requested);
        }
        query = statement with { Limit = Expr.Literal((long)limit) };
    }

    SqlResult result;
    var directory = Directory.CreateTempSubdirectory("puredb-inspect-");
    try
    {
        string copy = Path.Combine(directory.FullName, "snapshot.dbx");
        long size = CopyOffline(args[1], copy);
        using var db = new SqlDatabase(copy, new() { Storage = new() { VerifyOnOpen = true } });
        var catalog = db.Schema();
        result = operation switch
        {
            "info" => new(["format", "bytes", "tables", "views"], [["PUREDB01", size, catalog.Tables.Count, catalog.Views.Count]], ""),
            "tables" => new(["table"], catalog.Tables.Select(t => new object?[] { t.Name }).ToArray(), ""),
            "schema" => Schema(catalog.Table(args[2])),
            _ => db.QueryPrepared(query!, null)
        };
    }
    finally
    {
        directory.Delete(recursive: true);
    }
    Write(result, format);
    return 0;
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
{
    return Error(3, "Cannot read snapshot. Use an existing, offline, unencrypted native .dbx file and a writable temporary directory.");
}
catch (Exception e) when (e is SqlException or NotSupportedException or FormatException or ArgumentException or ArithmeticException or InvalidOperationException)
{
    // Never echo the input SQL, file path, values or exception messages.
    return Error(4, "Invalid or unsupported query, schema or data. Provide one SELECT or a valid table name.");
}

static int Error(int code, string message)
{
    Console.Error.WriteLine(message);
    return code;
}

static long CopyOffline(string path, string copy)
{
    // The live engine can repair a tail and publish sidecars. Give it only a private copy.
    using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
    Span<byte> header = stackalloc byte[8];
    input.ReadExactly(header);
    if (!header.SequenceEqual("PUREDB01"u8))
        throw new InvalidDataException();
    input.Position = 0;
    using var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    input.CopyTo(output);
    return output.Length;
}

static SqlResult Schema(SqlTable table)
{
    var key = table.PrimaryColumns();
    var rows = new List<object?[]>();
    for (int i = 0; i < table.Columns.Count; i++)
    {
        var column = table.Columns[i];
        if (!column.Hidden)
            rows.Add([column.Name, column.Type, column.NotNull || column.Primary, Array.IndexOf(key, i) + 1]);
    }
    return new(["column", "type", "not_null", "primary_key_ordinal"], rows, "");
}

static void Write(SqlResult result, string format)
{
    if (format == "json")
    {
        // Parallel arrays preserve duplicate column names and column order.
        using var json = new Utf8JsonWriter(Console.OpenStandardOutput());
        json.WriteStartObject();
        json.WriteStartArray("columns");
        foreach (string column in result.Columns)
            json.WriteStringValue(column);
        json.WriteEndArray();
        json.WriteStartArray("rows");
        foreach (var row in result.Rows)
        {
            json.WriteStartArray();
            foreach (var value in row)
                switch (value)
                {
                    case null: json.WriteNullValue(); break;
                    case bool b: json.WriteBooleanValue(b); break;
                    case int n: json.WriteNumberValue(n); break;
                    case double d when double.IsFinite(d): json.WriteNumberValue(d); break;
                    default: json.WriteStringValue(Text(value)); break;
                }
            json.WriteEndArray();
        }
        json.WriteEndArray();
        json.WriteEndObject();
        return;
    }

    Print(result.Columns);
    foreach (var row in result.Rows)
        Print(row.Select(Text));

    void Print(IEnumerable<string> cells)
    {
        if (format == "csv")
            Console.WriteLine(string.Join(",", cells.Select(s => "\"" + s.Replace("\"", "\"\"") + "\"")));
        else
            Console.WriteLine(string.Join(" | ", cells.Select(s => string.Concat(s.Select(c => char.IsControl(c) ? $"\\u{(int)c:X4}" : c.ToString())))));
    }
}

static string Text(object? value) => value switch
{
    null => @"\N",
    byte[] data => "base64:" + Convert.ToBase64String(data),
    _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
};
