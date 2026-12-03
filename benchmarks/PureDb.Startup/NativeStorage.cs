using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using PureDb;

internal static class NativeStorage
{
    private sealed record Sample(int Round, string Name, double Milliseconds, long AllocatedBytes);

    // 在报告所在卷创建本次独占的工作目录，便于在指定磁盘上复测。
    internal static string WorkDirectory(string report)
    {
        string parent = Path.GetDirectoryName(Path.GetFullPath(report))!;
        return Directory.CreateDirectory(Path.Combine(parent, "storage-" + Guid.NewGuid().ToString("N"))).FullName;
    }

    // 用 create 生成的同一份已关闭样本，验证两种交付方式及存储热路径。
    internal static async Task Run(string fixture, string report, int rounds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rounds, 1);
        string source = Path.Combine(Path.GetFullPath(fixture), "sql.pdb");
        if (!File.Exists(source + ".pidx") || !File.Exists(source + ".sidx-1-1"))
            throw new ArgumentException("Use a dataset created by PureDb.Startup create.");
        string work = WorkDirectory(report);
        var samples = new List<Sample>();
        byte[] expected = new byte[256];
        new Random(42).NextBytes(expected);
        void Measure(int round, string name, Action action)
        {
            long before = GC.GetTotalAllocatedBytes(true);
            long start = Stopwatch.GetTimestamp();
            action();
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (round >= 0)
                samples.Add(new(round, name, ms, GC.GetTotalAllocatedBytes(true) - before));
        }
        static void Check(bool ok)
        {
            if (!ok) throw new InvalidDataException("Native storage benchmark result mismatch.");
        }

        try
        {
            const string range = "SELECT id,index_key,value FROM records WHERE index_key BETWEEN 10 AND 20 ORDER BY index_key,id LIMIT 20";
            int rowCount;
            using (var db = new SqlDatabase(source))
                rowCount = checked((int)(long)db.Query("SELECT COUNT(*) FROM records").Rows[0][0]!);
            var ids = Enumerable.Range(0, rowCount).Where(id => id % 1000 is >= 10 and <= 20)
                .OrderBy(id => id % 1000).ThenBy(id => id).Take(20).ToArray();
            var buffered = new DatabaseOptions { Durability = Durability.Buffered, CheckpointIntervalBytes = 0 };
            string tiny = Path.Combine(work, "frames.pdb"), blobs = Path.Combine(work, "blobs.pdb");
            using (var db = new Database(tiny, buffered))
                for (int i = 0; i < 12000; i++)
                    await db.PutAsync(i, 1, expected);
            byte[] blob = new byte[256 * 1024];
            new Random(73).NextBytes(blob);
            using (var db = new Database(blobs, buffered))
                for (int i = 0; i < 64; i++)
                    await db.PutAsync(i, 1, blob);
            var batches = Enumerable.Range(0, 50).Select(batch => Enumerable.Range(batch * 1000, 1000)
                .Select(id => Mutation.Put(id, id % 100, expected)).ToArray()).ToArray();
            string mixed = Path.Combine(work, "two-tables.pdb");
            File.Copy(source, mixed);
            using var twoTables = new SqlDatabase(mixed, new() { CacheBytes = 0, Storage = buffered });
            await twoTables.ExecuteAsync("CREATE TABLE state(id INTEGER PRIMARY KEY,n INTEGER); INSERT INTO state VALUES(1,0)");
            Check(twoTables.Query(range).Rows.Count == ids.Length);

            for (int round = -1; round < rounds; round++)
            {
                foreach (bool indexed in round % 2 == 0 ? new[] { true, false } : new[] { false, true })
                {
                    string layout = indexed ? "indexed" : "log-only";
                    string path = Path.Combine(work, $"{round}-{layout}.pdb");
                    File.Copy(source, path);
                    if (indexed)
                    {
                        File.Copy(source + ".pidx", path + ".pidx");
                        File.Copy(source + ".sidx-1-1", path + ".sidx-1-1");
                    }
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    SqlDatabase db = null!;
                    Measure(round, layout + ".open", () => db = new SqlDatabase(path));
                    using (db)
                    {
                        SqlResult result = null!;
                        Measure(round, layout + ".first-range", () => result = db.Query(range));
                        Check(result.Rows.Count == ids.Length);
                        for (int i = 0; i < ids.Length; i++)
                            Check(Equals(result.Rows[i][0], (long)ids[i]) && Equals(result.Rows[i][1], (long)(ids[i] % 1000))
                                && ((byte[])result.Rows[i][2]!).AsSpan().SequenceEqual(expected));
                    }
                    // 每轮独立样本。上一轮关闭时生成的索引不会进入下一轮计时。
                    foreach (var file in Directory.EnumerateFiles(work, Path.GetFileName(path) + "*"))
                        File.Delete(file);
                }
                Measure(round, "eight-unrelated-writes-and-ranges", () =>
                {
                    for (int i = 0; i < 8; i++)
                    {
                        twoTables.ExecuteAsync("UPDATE state SET n=n+1 WHERE id=1").AsTask().GetAwaiter().GetResult();
                        var rows = twoTables.Query(range).Rows;
                        Check(rows.Count == ids.Length && Equals(rows[0][0], (long)ids[0]));
                    }
                });
                using (var db = new Database(tiny))
                    Measure(round, "verify-12000-frames", () => db.VerifyIntegrity());
                using (var db = new Database(blobs, new() { CacheBytes = 4096 }))
                    Measure(round, "read-256-blobs", () =>
                    {
                        for (int i = 0; i < 256; i++)
                        {
                            var record = db.Get(i % 64)!;
                            Check(record.Value.Length == blob.Length && record.Value[i * 997] == blob[i * 997]);
                        }
                    });
                foreach (var durability in new[] { Durability.Buffered, Durability.Full })
                {
                    using var db = new Database(Path.Combine(work, $"batch-{round}-{durability}.pdb"),
                        new() { Durability = durability, CheckpointIntervalBytes = 0 });
                    Measure(round, "batch-50000-" + durability, () =>
                    {
                        foreach (var batch in batches)
                            db.WriteAsync(batch).AsTask().GetAwaiter().GetResult();
                    });
                    Check(db.Count == 50000 && db.Get(49999)!.Value.AsSpan().SequenceEqual(expected));
                }
            }
            File.WriteAllText(report, JsonSerializer.Serialize(new
            {
                Runtime = Environment.Version.ToString(), Rows = rowCount, Rounds = rounds,
                CoreSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(Database).Assembly.Location))),
                Samples = samples
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }
}
