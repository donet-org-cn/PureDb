using System.Diagnostics;
using System.Runtime.InteropServices;
using FreeSql;
using Microsoft.EntityFrameworkCore;
using PureDb;
using PureDb.AdoNet;
using PureDb.FreeSql;
using PureDb.SqlSugar;

internal static class ReadBenchmark
{
    private const int RowCount = 1024;
    private const int Iterations = 20_000;
    private const int Repeats = 5;
    private const string Sql = "SELECT Name FROM items WHERE Id = @id";

    internal static async Task Run(string file)
    {
        using var native = new SqlDatabase(file, new() { Storage = new() { Access = DatabaseAccess.Shared } });
        await native.ExecuteAsync("CREATE TABLE items(Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, Score INTEGER, Payload BLOB NOT NULL)");
        await native.ExecuteTransactionAsync(Enumerable.Range(1, RowCount).Select(i => new PureDb.SqlCommand(
            "INSERT INTO items VALUES(@id,@name,NULL,X'')", new Dictionary<string, object?> { ["id"] = (long)i, ["name"] = $"note-{i}" })).ToArray());
        string connection = $"Data Source={file};Access=Shared";
        var options = new DbContextOptionsBuilder<OrmContext>().UsePureDb(connection).Options;
        await using var ef = new OrmContext(options);
        await ef.Database.OpenConnectionAsync();
        using var freeSql = new FreeSqlBuilder().UsePureDb(connection).UseGenerateCommandParameterWithLambda(true).Build();
        using var freeSqlConnection = new PureDbConnection(connection);
        freeSqlConnection.Open();
        using var sqlSugar = new PureDbSugarClient(connection);
        sqlSugar.Ado.Open();
        var compiled = EF.CompileQuery((OrmContext db, long id) => db.Rows.AsNoTracking().Where(row => row.Id == id).Select(row => row.Name).First());
        var prepared = native.PrepareQuery(Sql);
        var parameter = new Dictionary<string, object?>(1);
        string[] column = ["Name"];
        (string Name, Func<long, string> Read, int Count)[] paths =
        [
            ("PureDb direct", id => (string)native.ReadPrimaryKey("items", id, column).Rows[0][0]!, Iterations),
            ("PureDb SQL", id => { parameter["id"] = id; return (string)native.Query(Sql, parameter).Rows[0][0]!; }, Iterations),
            ("PureDb prepared SQL", id => { parameter["id"] = id; return (string)prepared.Execute(parameter).Rows[0][0]!; }, Iterations),
            ("EF Core LINQ", id => ef.Rows.AsNoTracking().Where(row => row.Id == id).Select(row => row.Name).First(), Iterations),
            ("EF Core CompileQuery", id => compiled(ef, id), Iterations),
            ("FreeSql open connection", id => freeSql.Select<OrmRow>().WithConnection(freeSqlConnection).Where(row => row.Id == id).Limit(1).ToList(row => row.Name)[0], Iterations),
            ("FreeSql per-call open", id => freeSql.Select<OrmRow>().Where(row => row.Id == id).Limit(1).ToList(row => row.Name)[0], 500),
            ("SqlSugar", id => sqlSugar.Queryable<OrmRow>().Where(row => row.Id == id).Select(row => row.Name).First(), Iterations)
        ];

        foreach (var path in paths)
            for (int i = 0; i < Math.Min(2 * RowCount, path.Count); i++)
                if (path.Read(Key(i)) != $"note-{Key(i)}")
                    throw new InvalidOperationException($"Unexpected lookup result from {path.Name}");

        var samples = paths.Select(_ => new (double Time, double Bytes)[Repeats]).ToArray();
        var expected = paths.Select(path => Enumerable.Range(0, path.Count).Sum(i => (long)$"note-{Key(i)}".Length)).ToArray();
        for (int round = 0; round < Repeats; round++)
            for (int offset = 0; offset < paths.Length; offset++)
            {
                int index = (round + offset) % paths.Length;
                var (name, read, count) = paths[index];
                long sum = 0;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; i++)
                    sum += read(Key(i)).Length;
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                samples[index][round] = (elapsed / count, (GC.GetAllocatedBytesForCurrentThread() - bytes) / (double)count);
                if (sum != expected[index])
                    throw new InvalidOperationException($"Unexpected timed result from {name}");
            }

        Console.WriteLine(FormattableString.Invariant($"{RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.FrameworkDescription}, {Repeats} rounds, {RowCount} rows"));
        for (int i = 0; i < paths.Length; i++)
        {
            var times = samples[i].Select(s => s.Time).Order().ToArray();
            var bytes = samples[i].Select(s => s.Bytes).Order().ToArray();
            var rounds = string.Join(", ", samples[i].Select(s => s.Time.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)));
            Console.WriteLine(FormattableString.Invariant($"{paths[i].Name,-24} {times[Repeats / 2],8:F3} us/op {bytes[Repeats / 2],9:F0} B/op {paths[i].Count,6} reads/round [{rounds}]"));
        }
    }

    private static long Key(int ordinal) => 1 + ((ordinal * 17) & (RowCount - 1));
}
