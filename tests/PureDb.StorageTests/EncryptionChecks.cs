using System.Security.Cryptography;
using PureDb;
using PureDb.AdoNet;

internal static class EncryptionChecks
{
    internal static async Task Run(string directory)
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var secret = DatabaseEncryption.FromKey(key);
        var options = new DatabaseOptions { Encryption = secret, Durability = Durability.Buffered, CheckpointIntervalBytes = 1 };
        byte[] marker = "原生密文检查-private-value-08aed70b"u8.ToArray();
        string file = Path.Combine(directory, "protected.pdb"), backup = file + ".backup";
        byte[] large = new byte[170003];
        RandomNumberGenerator.Fill(large);
        marker.CopyTo(large, 65530);
        long first;
        using (var db = new Database(file, options))
        {
            await db.PutAsync(1, long.MinValue, marker);
            first = new FileInfo(file).Length;
            await db.WriteAsync([Mutation.Put(2, long.MaxValue, large), Mutation.Put(3, 5, ReadOnlyMemory<byte>.Empty)]);
            Parallel.For(0, 8, _ => Check(db.Get(2)!.Value.AsSpan().SequenceEqual(large)));
            db.VerifyIntegrity();
            await db.CheckpointAsync();
            db.Backup(backup);
            Check(!File.Exists(file + ".pidx"));
        }
        byte[] complete = File.ReadAllBytes(file);
        Check(complete.AsSpan().StartsWith("PUREENC1"u8) && complete.AsSpan().IndexOf(marker) < 0);
        Check(File.ReadAllBytes(backup).AsSpan().SequenceEqual(complete));
        Reject<InvalidDataException>(() => new Database(file).Dispose());
        Reject<CryptographicException>(() => new Database(file, new() { Encryption = DatabaseEncryption.FromKey(RandomNumberGenerator.GetBytes(32)) }).Dispose());
        Check(File.ReadAllBytes(file).AsSpan().SequenceEqual(complete));
        foreach (long length in new[] { first + 1, first + 47, first + 48, first + 65000, complete.LongLength - 1 })
        {
            string partial = file + ".partial-" + length;
            File.WriteAllBytes(partial, complete.AsSpan(0, (int)length));
            using var recovered = new Database(partial, options);
            Check(recovered.Count == 1 && recovered.Get(1)!.Value.AsSpan().SequenceEqual(marker) && new FileInfo(partial).Length == first);
            await recovered.PutAsync(4, 5, marker);
        }
        foreach (int at in new[] { 25, (int)first + 2, (int)first + 38, (int)first + 55, complete.Length - 1 })
        {
            string bad = file + ".bad-" + at;
            var corrupt = complete.ToArray();
            corrupt[at] ^= 1;
            File.WriteAllBytes(bad, corrupt);
            Reject<CryptographicException>(() => new Database(bad, options).Dispose());
            Check(File.ReadAllBytes(bad).AsSpan().SequenceEqual(corrupt));
        }
        var shared = new DatabaseOptions { Encryption = secret, Access = DatabaseAccess.Shared, Durability = Durability.Buffered };
        using (var a = new Database(file, shared))
        using (var b = new Database(file, shared))
        {
            await a.PutAsync(1, 15, large);
            Check(b.Get(1)!.Value.AsSpan().SequenceEqual(large));
            await b.CompactAsync();
            Check(a.Get(2)!.Value.AsSpan().SequenceEqual(large));
            await a.PutAsync(9, 0, marker);
            Check(b.Get(9)!.Value.AsSpan().SequenceEqual(marker));
            b.VerifyIntegrity();
        }
        using (var db = new Database(backup, options)) Check(db.Count == 3 && db.Get(1)!.Value.AsSpan().SequenceEqual(marker));
        string original = file + ".original", migrated = file + ".migrated", rotated = file + ".rotated";
        var rotation = DatabaseEncryption.FromKey(RandomNumberGenerator.GetBytes(32));
        using (var db = new Database(original))
        {
            await db.PutAsync(15, 11, large);
            db.BackupEncrypted(migrated, secret);
        }
        using (var db = new Database(migrated, options))
        {
            Check(db.Get(15)!.Value.AsSpan().SequenceEqual(large));
            db.BackupEncrypted(rotated, rotation);
            Reject<IOException>(() => db.BackupEncrypted(rotated, rotation));
        }
        Reject<CryptographicException>(() => new Database(rotated, options).Dispose());
        using (var db = new Database(rotated, new() { Encryption = rotation }))
        {
            Check(db.Get(15)!.Value.AsSpan().SequenceEqual(large));
            Database.MaintenanceStage = stage =>
            {
                if (stage == "compact-data-synced")
                    Check(File.ReadAllBytes(rotated + ".compact").AsSpan().IndexOf(marker) < 0);
            };
            try { await db.CompactAsync(); }
            finally { Database.MaintenanceStage = null; }
        }
        string sql = Path.Combine(directory, "secret-sql.pdb");
        var password = DatabaseEncryption.FromPassword("密文测试 | native passphrase");
        var sqlOptions = new SqlDatabaseOptions { Storage = new() { Encryption = password } };
        using (var db = new SqlDatabase(sql, sqlOptions))
        {
            await db.ExecuteAsync("CREATE TABLE private_records(id INTEGER PRIMARY KEY,k INTEGER,b BLOB); CREATE INDEX hidden_idx ON private_records(k)");
            await db.ExecuteAsync("INSERT INTO private_records VALUES(1,10,@b)", new Dictionary<string, object?> { ["b"] = marker });
            await db.CheckpointAsync();
            await db.CompactAsync();
            Check(Equals(db.Query("SELECT id FROM private_records WHERE k>=10 ORDER BY k").Rows.Single()[0], 1L));
            db.Backup(sql + ".copy");
        }
        foreach (string name in Directory.EnumerateFiles(directory, "secret-sql.pdb*"))
        {
            byte[] contents = File.ReadAllBytes(name);
            Check(contents.AsSpan().IndexOf(marker) < 0 && contents.AsSpan().IndexOf("private_records"u8) < 0);
            Check(!name.Contains(".sidx-") && !name.EndsWith(".pidx"));
        }
        Reject<CryptographicException>(() => new Database(sql, new() { Encryption = DatabaseEncryption.FromPassword("incorrect") }).Dispose());
        using var connection = new PureDbConnection("Data Source=" + sql + ".copy") { Encryption = password };
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT b FROM private_records WHERE id=1";
        Check(((byte[])command.ExecuteScalar()!).AsSpan().SequenceEqual(marker));
    }

    private static void Check(bool correct)
    {
        if (!correct) throw new InvalidDataException("Native encryption roundtrip or confidentiality mismatch.");
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidDataException("Expected " + typeof(T).Name);
    }
}
