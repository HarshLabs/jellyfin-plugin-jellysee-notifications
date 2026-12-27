using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.JellySeeNotifications.Core;

// Single writer, append + fsync before in-memory mutation. Snapshot rename precedes journal truncation.
public sealed class Journal : IDisposable
{
    public const int MaxRecord = 128 * 1024;
    public const long MaxFile = 192L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = 12, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private StateDirectory files = null!;
    private readonly StateIoWorker io;
    private FileStream? writer;
    private long operations;
    private long snapshotBytes;
    public State State { get; private set; } = new();
    public bool RecoveredCorruption { get; private set; }
    public long DiskBytes
    {
        get
        {
            try { return io.Invoke(() => files.Length("journal.ndjson") + files.Length("snapshot.bin")); }
            catch (Exception ex) when (ex is IOException and not StatePersistenceException or UnauthorizedAccessException) { throw new StatePersistenceException(ex); }
        }
    }
    private sealed record Entry(long Seq, Change[] Changes);
    private sealed record Envelope(string Payload, string Sha256);
    private sealed record Header(long Seq, int Format);

    public Journal(string directory, string? pluginDataPath = null)
        : this(directory, pluginDataPath, CancellationToken.None, StateIoWorker.DefaultTimeout) { }

    internal Journal(string directory, string? pluginDataPath, CancellationToken ct, TimeSpan timeout, StateOwnership? ownership = null, bool versioned = false)
    {
        io = new StateIoWorker(ct, timeout, () => { try { writer?.Dispose(); } finally { files?.Dispose(); } });
        ownership?.Attach(io);
        try
        {
            io.Invoke(() =>
            {
                string original = directory;
                if (versioned) { RefuseNewerSchema(original); directory = Path.Combine(directory, "v" + SchemaVersion); }
                files = new StateDirectory(directory, pluginDataPath ?? Path.GetDirectoryName(Path.GetFullPath(directory))!, io.Token);
                bool missingMarker = versioned && files.Length("migration.complete") == 0;
                if (missingMarker && files.Length("journal.ndjson") == 0 &&
                    (files.Length("snapshot.bin") == 0 || InterruptedCopy(original, pluginDataPath)))
                {
                    // Read the legacy pair in place. Nothing appears in v6 until
                    // the complete imported snapshot can be published atomically.
                    using var source = new StateDirectory(original, pluginDataPath ?? Path.GetDirectoryName(Path.GetFullPath(original))!, io.Token);
                    Load(source);
                    foreach (var n in State.Notices.Values.ToArray())
                        State.Notices[n.EventId] = n with { Origin = "recovery", FirstSeenAt = n.FirstSeenAt == 0 ? n.QueuedAt : n.FirstSeenAt };
                    CompactCore();
                }
                else Load(files);
                if (missingMarker)
                {
                    var marker = files.Create("migration.complete.tmp");
                    try { marker.Stream.WriteByte(1); files.Replace(marker.Name, marker.Stream, "migration.complete"); }
                    finally { marker.Stream.Dispose(); files.Discard(marker.Name); }
                }
                writer!.Seek(0, SeekOrigin.End);
            });
        }
        catch
        {
            io.Dispose();
            ct.ThrowIfCancellationRequested();
            // A new worker is safe only once the old worker closed every handle.
            throw;
        }
    }
    // 1.1.x copied the snapshot before the log. Only an exact raw copy
    // with its companion missing can be completed from the legacy pair.
    private bool InterruptedCopy(string original, string? root)
    {
        using var legacy = new StateDirectory(original, root ?? Path.GetDirectoryName(Path.GetFullPath(original))!, io.Token);
        long length = files.Length("snapshot.bin");
        if (length > MaxFile || length != legacy.Length("snapshot.bin") || legacy.Length("journal.ndjson") == 0) return false;
        io.AllowTransfer(length * 2);
        using var before = legacy.Read("snapshot.bin")!;
        using var after = files.Read("snapshot.bin")!;
        byte[] left = new byte[65536], right = new byte[left.Length];
        while (length > 0)
        {
            io.Token.ThrowIfCancellationRequested();
            int size = (int)Math.Min(length, left.Length);
            before.ReadExactly(left, 0, size);
            after.ReadExactly(right, 0, size);
            if (!left.AsSpan(0, size).SequenceEqual(right.AsSpan(0, size))) return false;
            length -= size;
        }
        return true;
    }
    internal const int SchemaVersion = 6;
    // Forward-compatible downgrade guard. A newer release migrates into v7+ and
    // leaves v6 untouched; if an older copy is ever loaded again (Jellyfin can
    // revive a stale version folder), diffing v6 would announce everything that
    // changed since the upgrade. Refuse to open instead: no state, no alerts,
    // and the supervisor reports stateUnavailable until the newer version runs.
    // Every future schema keeps this check against versions above its own.
    // An empty marker is an unfinished migration (same rule as v6 below), not proof.
    private static void RefuseNewerSchema(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (string entry in Directory.EnumerateDirectories(root, "v*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(entry);
            if (name.Length > 1 && name.Length <= 6 && name[1..].All(char.IsAsciiDigit) && int.Parse(name[1..], System.Globalization.CultureInfo.InvariantCulture) > SchemaVersion
                && new FileInfo(Path.Combine(entry, "migration.complete")) is { Exists: true, Length: > 0 })
                throw new NewerStateException();
        }
    }
    private static byte[] Encode<T>(T value)
    {
        string payload = JsonSerializer.Serialize(value, Json);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(payload, Identity.Hash(payload)), Json);
        if (bytes.Length > MaxRecord) throw new InvalidDataException("Record cap");
        return bytes;
    }
    private static T Decode<T>(byte[] bytes)
    {
        var env = JsonSerializer.Deserialize<Envelope>(bytes, Json) ?? throw new InvalidDataException();
        if (env.Payload is null || env.Sha256 != Identity.Hash(env.Payload)) throw new InvalidDataException("Checksum");
        return JsonSerializer.Deserialize<T>(env.Payload, Json) ?? throw new InvalidDataException();
    }
    // ReadLine would allocate without a bound before detecting hostile input.
    private int ReadByte(FileStream input) { io.Token.ThrowIfCancellationRequested(); return input.ReadByte(); }
    private byte[]? Line(FileStream input)
    {
        using var line = new MemoryStream();
        while (true)
        {
            int b = ReadByte(input);
            if (b < 0) { if (line.Length != 0) throw new InvalidDataException("Truncated record"); return null; }
            if (b == '\n') return line.ToArray();
            if (line.Length >= MaxRecord) throw new InvalidDataException("Record cap");
            line.WriteByte((byte)b);
        }
    }
    private byte[] ReadExact(FileStream input, int size)
    {
        byte[] bytes = new byte[size];
        int position = 0;
        while (position < size)
        {
            io.Token.ThrowIfCancellationRequested();
            int read = input.Read(bytes.AsSpan(position));
            if (read == 0) throw new InvalidDataException("Truncated snapshot");
            position += read;
        }
        return bytes;
    }
    private static void WriteLine(FileStream output, byte[] bytes) { output.Write(bytes); output.WriteByte((byte)'\n'); }
    private void Load(StateDirectory source)
    {
        snapshotBytes = Math.Min(MaxFile, source.Length("snapshot.bin"));
        io.AllowTransfer(snapshotBytes + Math.Min(MaxFile, source.Length("journal.ndjson")));
        using var snapshot = source.Read("snapshot.bin");
        if (snapshot is not null)
        {
            try
            {
                var input = snapshot;
                if (input.Length > MaxFile) throw new InvalidDataException("Snapshot cap");
                var header = Decode<Header>(Line(input) ?? throw new InvalidDataException());
                if (header.Format != 3 || header.Seq < 0) throw new InvalidDataException();
                State restored = new(); long count = 0;
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (true)
                {
                    int kind = ReadByte(input);
                    if (kind == 4)
                    {
                        byte[] footer = ReadExact(input, 40);
                        if (BinaryPrimitives.ReadInt64LittleEndian(footer.AsSpan(0, 8)) != count || !CryptographicOperations.FixedTimeEquals(footer.AsSpan(8), digest.GetHashAndReset()) || ReadByte(input) != -1)
                            throw new InvalidDataException("Snapshot footer");
                        break;
                    }
                    if (kind is < 0 or > 3) throw new InvalidDataException("Incomplete snapshot");
                    digest.AppendData([(byte)kind]);
                    byte[] payload;
                    Change change;
                    if (kind == 0)
                    {
                        byte[] length = ReadExact(input, 4); digest.AppendData(length);
                        int size = BinaryPrimitives.ReadInt32LittleEndian(length);
                        if (size is < 1 or > MaxRecord) throw new InvalidDataException("Snapshot record cap");
                        payload = ReadExact(input, size);
                        var entry = Decode<Entry>(payload);
                        if (entry.Seq != header.Seq || entry.Changes.Length != 1) throw new InvalidDataException();
                        change = entry.Changes[0];
                    }
                    else if (kind == 1) { payload = ReadExact(input, CompactCodec.TitleBytes); change = new() { Kind = "title", Title = CompactCodec.Title(payload) }; }
                    else if (kind == 2) { payload = ReadExact(input, CompactCodec.TombstoneBytes); change = new() { Kind = "remove", Tombstone = CompactCodec.Tombstone(payload) }; }
                    else { payload = ReadExact(input, 20); change = new() { Kind = "life", Lifecycle = CompactCodec.Lifecycle(payload) }; }
                    restored.Apply(change); digest.AppendData(payload); count++;
                }
                restored.Seq = header.Seq; State = restored;
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or NullReferenceException or OverflowException)
            {
                // Copy through a new exclusive file; never open/truncate an existing
                // quarantine destination, including an attacker-installed link.
                using var quarantine = files.Rewrite("snapshot.bin.corrupt", snapshot, Math.Min(snapshot.Length, MaxFile));
                snapshot.Dispose();
                if (source == files) files.Remove("snapshot.bin");
                RecoveredCorruption = true;
            }
        }
        using var log = source.Read("journal.ndjson");
        if (log is null) { if (source == files) writer = files.Rewrite("journal.ndjson", null, 0); return; }
        long good = 0, covered = 0, snapshotSeq = State.Seq;
        (long Offset, long Seq)? redundant = null;
        try
        {
            byte[]? line;
            while ((line = Line(log)) is not null)
            {
                if (log.Position > MaxFile) throw new InvalidDataException("Journal cap");
                var entry = Decode<Entry>(line);
                if (entry.Seq < 1 || entry.Changes is null || entry.Changes.Length is 0 or > 256) throw new InvalidDataException("Invalid transaction");
                if (entry.Seq > State.Seq)
                {
                    if (entry.Seq != State.Seq + 1 || entry.Changes.Length > 256) throw new InvalidDataException("Sequence gap");
                    // A crash before snapshot replacement may leave a repeated
                    // suffix. Reclaim only trailing transactions that were
                    // exact no-ops, after validating them normally.
                    if (entry.Changes.All(ReassertsExistingRow)) redundant ??= (good, State.Seq);
                    else redundant = null;
                    State.Transaction(entry.Changes);
                    State.Seq = entry.Seq;
                }
                else if (State.Seq == snapshotSeq) covered = log.Position;
                good = log.Position;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException or NullReferenceException or OverflowException)
        {
            RecoveredCorruption = true;
            // Keep the original evidence before replacing a dependent suffix
            // with its verified prefix. A failed copy aborts the open.
            using var quarantine = files.Rewrite("journal.ndjson.corrupt", log, Math.Min(log.Length, MaxFile));
        }
        if (source != files) return;
        // Recovery and future appends use a fresh exclusive inode. Existing hard
        // links cannot turn a replay-tail repair into an outside-file truncation.
        if (redundant is { } suffix) (good, State.Seq) = suffix;
        writer = files.Rewrite("journal.ndjson", log, good - covered, closeInput: true, offset: covered);
    }

    private bool ReassertsExistingRow(Change c)
    {
        if (c.RecoveryItem is { } item) return State.RecoveryItems.GetValueOrDefault(item.Key) == item;
        return c.Library is { } lib && State.Libraries.TryGetValue(lib.DirectoryKey, out var old) &&
            old with { Locations = lib.Locations } == lib && old.Locations.SequenceEqual(lib.Locations);
    }
    public void Commit(params Change[] changes)
    {
        try { io.Invoke(() => CommitCore(changes)); }
        catch (Exception ex) when (ex is IOException and not StatePersistenceException or InvalidDataException or UnauthorizedAccessException) { throw new StatePersistenceException(ex); }
    }
    private void CommitCore(Change[] changes)
    {
        if (changes.Length is 0 or > 256) throw new InvalidDataException("Transaction cap");
        State.Transaction(changes, dryRun: true);
        if (writer!.Length + MaxRecord + 1 > MaxFile / 2) CompactCore();
        long seq = checked(State.Seq + 1);
        byte[] bytes = Encode(new Entry(seq, changes));
        files.Verify("journal.ndjson", writer!);
        WriteLine(writer!, bytes); writer!.Flush(true);
        State.Transaction(changes);
        State.Seq = seq; operations++;
    }
    public void MaybeCompact() { if (operations >= 4096) Compact(); }
    public void Compact()
    {
        try { io.Invoke(CompactCore); }
        catch (Exception ex) when (ex is IOException and not StatePersistenceException or InvalidDataException or UnauthorizedAccessException) { throw new StatePersistenceException(ex); }
    }
    private void CompactCore()
    {
        // The old destination is replaced without inspecting or opening it.
        io.AllowTransfer(snapshotBytes + (writer?.Length ?? 0));
        State.ValidateInvariants();
        var temp = files.Create("snapshot.tmp");
        var overflow = new List<Change>();
        var tail = new List<byte[]>();
        long next = State.Seq;
        try
        {
            using var output = temp.Stream;
            WriteLine(output, Encode(new Header(State.Seq, 3)));
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); long count = 0;
            // Write notices last. The v6 reader counts the outbox after every
            // row. Reserve their exact size before packing recovery evidence.
            // Handoff samples access again. At=0 forces the old reader to
            // refresh a discarded cached audience too.
            var notices = State.Notices.Values.ToDictionary(n => n.EventId, n => Encode(new Entry(State.Seq,
                [new() { Kind = "notice", Notice = n.Audience.Length == 0 ? n : n with { Audience = [], At = 0 } }])));
            long reserved = 41 + notices.Values.Sum(bytes => 5L + bytes.Length);
            foreach (var c in State.Snapshot())
            {
                io.Token.ThrowIfCancellationRequested();
                byte kind = c.Kind == "title" ? (byte)1 : c.Kind == "remove" && c.Tombstone!.UnannouncedAdd is null ? (byte)2 : c.Kind == "life" ? (byte)3 : (byte)0;
                byte[] bytes = kind == 1 ? CompactCodec.Encode(c.Title!) : kind == 2 ? CompactCodec.Encode(c.Tombstone!) : kind == 3 ? CompactCodec.Encode(c.Lifecycle!) : c.Notice != null ? notices[c.Notice.EventId] : Encode(new Entry(State.Seq, [c]));
                // Both are keyed replacements. The last 96 MiB of the log
                // can hold 200,000 packed recovery rows (352 bytes each)
                // plus the 28 MiB library budget, with room for an append.
                if (c.Kind is "library" or "recoveryItem" && output.Position + 5 + bytes.Length + reserved > MaxFile)
                {
                    if (c.Kind == "library") tail.Add(Encode(new Entry(checked(++next), [c])));
                    else overflow.Add(c);
                    continue;
                }
                output.WriteByte(kind); digest.AppendData([kind]);
                if (kind == 0)
                {
                    byte[] length = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
                    output.Write(length); digest.AppendData(length);
                }
                output.Write(bytes); digest.AppendData(bytes); count++;
                if (output.Length > MaxFile - 41) throw new InvalidDataException("Snapshot cap");
            }
            output.WriteByte(4);
            byte[] footer = new byte[40]; BinaryPrimitives.WriteInt64LittleEndian(footer.AsSpan(0, 8), count);
            digest.GetHashAndReset().CopyTo(footer, 8); output.Write(footer);
            // Publish the suffix twice. Before snapshot replacement it just
            // reasserts existing keys. After replacement it supplies the rows
            // that didn't fit. Either snapshot therefore works with this log.
            foreach (var group in overflow.Chunk(200))
            {
                io.Token.ThrowIfCancellationRequested();
                tail.Add(Encode(new Entry(checked(++next), group)));
            }
            if (tail.Count != 0)
            {
                long length = tail.Sum(line => line.Length + 1L);
                if (length > MaxFile / 2 || length + (writer?.Length ?? 0) > MaxFile)
                    throw new InvalidDataException("Journal cap");
                writer ??= files.Rewrite("journal.ndjson", null, 0);
                files.Verify("journal.ndjson", writer);
                foreach (var line in tail) WriteLine(writer, line);
                writer.Flush(true);
            }
            files.Replace(temp.Name, output, "snapshot.bin");
            snapshotBytes = output.Length;
        }
        finally
        {
            temp.Stream.Dispose();
            files.Discard(temp.Name);
        }
        // MoveFileEx overwrite may reject an open destination despite Delete
        // sharing. The flushed snapshot is already durable before closing the
        // old journal; failure now is recovered by replay on a fresh worker.
        writer?.Dispose();
        var log = files.Create("journal.ndjson.tmp");
        try
        {
            foreach (var line in tail) WriteLine(log.Stream, line);
            files.Replace(log.Name, log.Stream, "journal.ndjson");
            writer = log.Stream;
            State.Seq = next;
            operations = 0;
        }
        catch { log.Stream.Dispose(); files.Discard(log.Name); throw; }
    }
    internal bool CanRestart => io.CanRestart;
    public void Dispose() => io.Dispose();
}

public sealed class StatePersistenceException(Exception inner) : IOException("Plugin state could not be written", inner);

// Thrown when state written by a newer plugin release is present.
internal sealed class NewerStateException() : IOException("Newer notification state present; refusing to diff from an older schema");
