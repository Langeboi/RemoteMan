using System.Data;
using System.Data.Common;
using RemoteMan.Core.Chat;

namespace RemoteMan.Data;

/// <summary>
/// Team chat in the same database as the entries. Messages are numbered by row 2 of
/// remoteman_meta inside the write transaction (the same trick as entry revisions), so
/// "new since N" is one range read and nobody can skip a message that commits late.
/// </summary>
public abstract partial class SqlDataSource : IChatSource
{
    public virtual bool SupportsChat => true;

    /// <summary>Creates <c>remoteman_chat_files</c>; null where files aren't offered. Run apart from the other tables,
    /// so a login that may not create tables still works (without files) until someone who may has connected once.</summary>
    protected virtual string? ChatFilesTableSql => null;
    protected bool ChatFilesReady { get; private set; }
    public bool SupportsChatFiles => SupportsChat && ChatFilesTableSql is not null && ChatFilesReady;

    private async Task InitializeChatFilesAsync(DbConnection c, CancellationToken ct)
    {
        if (ChatFilesTableSql is { } sql) ChatFilesReady = await EnsureTableAsync(c, "remoteman_chat_files", sql, ct);
    }

    public async Task PostChatFileAsync(StoredChatFile f, CancellationToken ct = default)
    {
        if (!SupportsChatFiles) throw new NotSupportedException("This database can't store chat files yet: someone who may create tables has to connect once.");
        try
        {
            await using var c = await OpenAsync(ct);
            await ExecAsync(c, "INSERT INTO remoteman_chat_files (id, room_id, sender, sent_at, size, data) VALUES (@id, @room, @sender, @at, @size, @data)", ct, null,
                ("@id", f.Id.ToString()), ("@room", f.RoomId.ToString()), ("@sender", f.Sender), ("@at", f.SentAt.ToUnixTimeMilliseconds()),
                ("@size", (long)f.Blob.Length), ("@data", f.Blob));
        }
        catch (DbException ex) when (IsPermissionDenied(ex))
        {
            throw new UnauthorizedAccessException($"Your database login{(DatabaseUser is { } u ? $" ({u})" : "")} can't send files.");
        }
    }

    public async Task<StoredChatFile?> GetChatFileAsync(Guid id, CancellationToken ct = default)
    {
        if (!SupportsChatFiles) return null;
        await using var c = await OpenAsync(ct);
        var rows = await QueryAsync(c, "SELECT room_id, sender, sent_at, data FROM remoteman_chat_files WHERE id = @id",
            r => new StoredChatFile(id, r.Id(0), r.GetString(1), r.Time(2), (byte[])r.GetValue(3)), ct, ("@id", id.ToString()));
        return rows.FirstOrDefault();
    }

    protected virtual string? AfterChatWriteSql => null;

    private static string Members(IReadOnlyList<string> m) => string.Join("\n", m);
    private static IReadOnlyList<string> Members(object v) =>
        v is DBNull or null ? [] : v.ToString()!.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public async Task<IReadOnlyList<ChatRoom>> GetChatRoomsAsync(CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        return await QueryAsync(c, "SELECT id, kind, name, members, created_by, updated_at, deleted FROM remoteman_chat_rooms",
            r => new ChatRoom(r.Id(0), (ChatRoomKind)r.Int(1), r.TextOrNull(2), Members(r.GetValue(3)), r.TextOrNull(4), r.Time(5), r.Flag(6)), ct);
    }

    public async Task SaveChatRoomAsync(ChatRoom room, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await UpsertAsync(c, tx,
            "UPDATE remoteman_chat_rooms SET kind=@kind, name=@name, members=@members, updated_at=@at, deleted=@del WHERE id=@id",
            "INSERT INTO remoteman_chat_rooms (id, kind, name, members, created_by, updated_at, deleted) VALUES (@id, @kind, @name, @members, @by, @at, @del)",
            [
                ("@id", room.Id.ToString()), ("@kind", (int)room.Kind), ("@name", room.Name), ("@members", Members(room.Members)),
                ("@by", room.CreatedBy), ("@at", room.UpdatedAt.ToUnixTimeMilliseconds()), ("@del", room.Deleted ? 1 : 0),
            ], ct);
        // Rooms change rarely; a chat signal makes the others reload their room list.
        await BumpChatAsync(c, tx, ct);
        await tx.CommitAsync(ct);
    }

    private async Task<long> BumpChatAsync(DbConnection c, DbTransaction tx, CancellationToken ct)
    {
        var seq = await LongAsync(c, NextCounterSql(2), ct, tx);
        if (AfterChatWriteSql is { } notify) await ExecAsync(c, notify, ct, tx, ("@rev", seq));
        return seq;
    }

    public async Task<StoredChatMessage> PostChatMessageAsync(StoredChatMessage m, CancellationToken ct = default)
    {
        try { return await PostCoreAsync(m, ct); }
        catch (DbException ex) when (IsPermissionDenied(ex))
        {
            throw new UnauthorizedAccessException($"Your database login{(DatabaseUser is { } u ? $" ({u})" : "")} can only read, so it can't send chat messages.");
        }
    }

    private async Task<StoredChatMessage> PostCoreAsync(StoredChatMessage m, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        // The number is taken first: that locks the counter row, so two retries of one message can't both insert.
        var seq = await BumpChatAsync(c, tx, ct);
        if (await ScalarAsync(c, "SELECT seq FROM remoteman_chat_messages WHERE id = @id", ct, tx, ("@id", m.Id.ToString())) is { } existing)
        {
            await tx.RollbackAsync(ct);
            return m with { Seq = Convert.ToInt64(existing) };
        }
        await ExecAsync(c, "INSERT INTO remoteman_chat_messages (seq, id, room_id, sender, sent_at, body) VALUES (@seq, @id, @room, @sender, @at, @body)", ct, tx,
            ("@seq", seq), ("@id", m.Id.ToString()), ("@room", m.RoomId.ToString()), ("@sender", m.Sender),
            ("@at", m.SentAt.ToUnixTimeMilliseconds()), ("@body", m.Payload));
        await tx.CommitAsync(ct);
        return m with { Seq = seq };
    }

    public async Task<IReadOnlyList<StoredChatMessage>> GetChatMessagesAsync(long sinceSeq, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        return await QueryAsync(c, "SELECT seq, id, room_id, sender, sent_at, body FROM remoteman_chat_messages WHERE seq > @seq ORDER BY seq",
            r => new StoredChatMessage(r.Long(0), r.Id(1), r.Id(2), r.GetString(3), r.Time(4), r.GetString(5)), ct, ("@seq", sinceSeq));
    }

    public async Task<long> GetChatSeqAsync(CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        return await LongAsync(c, "SELECT rev FROM remoteman_meta WHERE id = 2", ct);
    }

    public async Task<IReadOnlyDictionary<Guid, long>> GetChatReadsAsync(string user, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        var d = new Dictionary<Guid, long>();
        foreach (var (room, seq) in await QueryAsync(c, "SELECT room_id, last_read FROM remoteman_chat_reads WHERE user_name = @user",
                     r => (r.GetString(0), r.Long(1)), ct, ("@user", user)))
            if (Guid.TryParse(room, out var id)) d[id] = seq;
        return d;
    }

    public async Task SetChatReadAsync(string user, Guid roomId, long seq, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        var args = new (string, object?)[] { ("@user", user), ("@room", roomId.ToString()), ("@seq", seq) };
        // Never moves backwards (two PCs of the same person).
        if (await ExecAsync(c, "UPDATE remoteman_chat_reads SET last_read = @seq WHERE user_name = @user AND room_id = @room AND last_read < @seq", ct, null, args) > 0) return;
        if (await LongAsync(c, "SELECT COUNT(*) FROM remoteman_chat_reads WHERE user_name = @user AND room_id = @room", ct, null, args) > 0) return;
        try { await ExecAsync(c, "INSERT INTO remoteman_chat_reads (user_name, room_id, last_read) VALUES (@user, @room, @seq)", ct, null, args); }
        catch (DbException) when (!ct.IsCancellationRequested) { /* the other PC inserted it a moment ago */ }
    }

    public async Task<IReadOnlyList<string>> GetChatUsersAsync(CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        return await QueryAsync(c, "SELECT DISTINCT user_name FROM remoteman_chat_reads", r => r.GetString(0), ct);
    }

    public async Task<int> DeleteChatMessagesAsync(DateTimeOffset before, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        var cutoff = ("@at", (object?)before.ToUnixTimeMilliseconds());
        if (SupportsChatFiles)
        {
            try { await ExecAsync(c, "DELETE FROM remoteman_chat_files WHERE sent_at < @at", ct, null, cutoff); }
            catch (DbException ex) when (IsPermissionDenied(ex)) { }
        }
        try { return await ExecAsync(c, "DELETE FROM remoteman_chat_messages WHERE sent_at < @at", ct, null, cutoff); }
        catch (DbException ex) when (IsPermissionDenied(ex)) { return 0; }
    }
}
