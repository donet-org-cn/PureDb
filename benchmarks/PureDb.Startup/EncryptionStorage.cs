using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using PureDb;

internal static class EncryptionStorage
{
    internal static async Task Run(string report, int rounds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rounds, 1);
        const int count = 8192, batchSize = 128;
        var secret = DatabaseEncryption.FromKey(RandomNumberGenerator.GetBytes(32));
        string work = NativeStorage.WorkDirectory(report);
        var results = new List<object>();
        byte[] value = new byte[256];
        new Random(71).NextBytes(value);
        var batches = Enumerable.Range(0, count / batchSize).Select(batch =>
            Enumerable.Range(batch * batchSize, batchSize).Select(i => Mutation.Put(i, i % 20, value)).ToArray()).ToArray();
        try
        {
            for (int round = -1; round < rounds; round++)
            {
                foreach (bool encrypted in round % 2 == 0 ? new[] { false, true } : new[] { true, false })
                {
                    string path = Path.Combine(work, $"{round}-{encrypted}.pdb");
                    var options = new DatabaseOptions { Encryption = encrypted ? secret : null, Durability = Durability.Buffered, CheckpointIntervalBytes = 0 };
                    using (var db = new Database(path, options))
                    {
                        long start = Stopwatch.GetTimestamp();
                        foreach (var batch in batches) await db.WriteAsync(batch);
                        Record("insert_8192_buffered", start, new FileInfo(path).Length);
                        db.VerifyIntegrity();
                    }
                    long opening = Stopwatch.GetTimestamp();
                    using (var db = new Database(path, options))
                    {
                        Record("reopen_8192", opening, new FileInfo(path).Length);
                        long start = Stopwatch.GetTimestamp();
                        for (int i = 0; i < count; i++)
                        {
                            var record = db.Get(i * 7919 % count);
                            if (record is null || !record.Value.AsSpan().SequenceEqual(value))
                                throw new InvalidDataException("Encrypted benchmark data mismatch.");
                        }
                        Record("read_8192", start, new FileInfo(path).Length);
                        start = Stopwatch.GetTimestamp();
                        db.Backup(path + ".copy");
                        Record("backup_8192", start, new FileInfo(path + ".copy").Length);
                    }
                    using var copy = new Database(path + ".copy", options);
                    if (copy.Count != count || !copy.Get(5)!.Value.AsSpan().SequenceEqual(value))
                        throw new InvalidDataException("Encrypted benchmark backup mismatch.");
                    void Record(string name, long start, long fileBytes)
                    {
                        if (round >= 0)
                            results.Add(new { Round = round, Encrypted = encrypted, Name = name, Milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds, MainFileBytes = fileBytes });
                    }
                }
            }
            File.WriteAllText(report, JsonSerializer.Serialize(new { Rows = count, ValueBytes = value.Length, BatchSize = batchSize,
                Rounds = rounds, CoreSHA256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(Database).Assembly.Location))), Samples = results },
                new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { Directory.Delete(work, recursive: true); }
    }
}
