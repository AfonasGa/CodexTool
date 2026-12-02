using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

enum TrayFace { Closed, Recent, Idle, Working, Success, Error, Approval }

sealed class TrayStateIcons : IDisposable
{
    readonly Dictionary<TrayFace, Icon> icons = new Dictionary<TrayFace, Icon>();

    public TrayStateIcons(Size size)
    {
        foreach (TrayFace face in Enum.GetValues(typeof(TrayFace)))
            using (var stream = typeof(TrayStateIcons).Assembly.GetManifestResourceStream(Resource(face)))
                icons.Add(face, new Icon(stream, size));
    }

    public Icon this[TrayFace face] { get { return icons[face]; } }
    public static string Key(TrayFace face) { return face.ToString().ToLowerInvariant(); }
    public static string Resource(TrayFace face) { return "Tray." + Key(face) + ".ico"; }
    public void Dispose() { foreach (var icon in icons.Values) icon.Dispose(); }
}

sealed class TraySignals
{
    DateTime idleSince;
    bool wasBusy;
    public TrayFace Face { get; private set; }

    public TrayFace Evaluate(bool open, bool busy, bool approval, long success, long error, DateTime now)
    {
        if (!open)
        {
            idleSince = DateTime.MinValue;
            wasBusy = false;
            return Face = TrayFace.Closed;
        }
        if (idleSince == DateTime.MinValue || wasBusy || busy) idleSince = now;
        wasBusy = busy;
        if (approval) return Face = TrayFace.Approval;
        if (busy) return Face = TrayFace.Working;
        long seconds = new DateTimeOffset(now).ToUnixTimeSeconds();
        if (error > 0 && error >= success && seconds - error < 60) return Face = TrayFace.Error;
        if (success > 0 && seconds - success < 20) return Face = TrayFace.Success;
        return Face = now.Subtract(idleSince).TotalMinutes < 10 ? TrayFace.Recent : TrayFace.Idle;
    }

    public static string Label(TrayFace face)
    {
        switch (face)
        {
            case TrayFace.Closed: return "Codex закрыт";
            case TrayFace.Working: return "Codex работает";
            case TrayFace.Success: return "Задача завершилась";
            case TrayFace.Error: return "Задача завершилась с ошибкой";
            case TrayFace.Approval: return "Codex ждёт разрешения";
            default: return "Codex ожидает задачу";
        }
    }
}

static class ApprovalMarker
{
    public static string CodexHome
    {
        get { return Environment.GetEnvironmentVariable("CODEX_HOME") ??
            Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ??
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"); }
    }

    static string DirectoryPath { get { return Path.Combine(CodexHome, "codex-tool-tray"); } }

    public static void HandleHook()
    {
        try
        {
            string input = Console.In.ReadToEnd();
            var data = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 }
                .Deserialize<Dictionary<string, object>>(input);
            Guid id;
            if (!Guid.TryParse(DiscordPipe.Value(data, "session_id") as string, out id)) return;
            string path = MarkerPath(id);
            string name = DiscordPipe.Value(data, "hook_event_name") as string;
            if (name == "PermissionRequest")
            {
                Directory.CreateDirectory(DirectoryPath);
                Guid turn;
                File.WriteAllText(path, Guid.TryParse(DiscordPipe.Value(data, "turn_id") as string, out turn)
                    ? turn.ToString("N") : "");
            }
            else if (name == "PostToolUse" || name == "PostToolUseFailure" || name == "UserPromptSubmit" ||
                name == "Stop" || name == "SessionEnd" || name == "Interrupt") File.Delete(path);
        }
        catch (Exception) { }
    }

    static string MarkerPath(Guid id) { return Path.Combine(DirectoryPath, id.ToString("N") + ".pending"); }

    public static long PendingAt(string sessionId, string turnId)
    {
        Guid id;
        if (!Guid.TryParse(sessionId, out id)) return 0;
        try
        {
            var file = new FileInfo(MarkerPath(id));
            if (!file.Exists || file.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-2)) return 0;
            string recorded = File.ReadAllText(file.FullName);
            Guid turn;
            if (recorded.Length > 0 && (!Guid.TryParse(turnId, out turn) || recorded != turn.ToString("N"))) return 0;
            return new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeSeconds();
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }
}

sealed class TurnFailure
{
    public string ThreadId, TurnId;
    public long Time;
}

static class HistoryFailures
{
    const string Query = "SELECT thread_id,turn_id,coalesce(completed_at,started_at) FROM thread_turns " +
        "WHERE status='failed' AND coalesce(completed_at,started_at)>=? ORDER BY 3 DESC LIMIT 50";

    public static List<TurnFailure> Read(long after)
    {
        var result = new List<TurnFailure>();
        var path = Path.Combine(ApprovalMarker.CodexHome, "thread_history_1.sqlite");
        if (!File.Exists(path)) return result;
        IntPtr database = IntPtr.Zero, statement = IntPtr.Zero;
        try
        {
            if (sqlite3_open_v2(Utf8(path), out database, 1, IntPtr.Zero) != 0 ||
                sqlite3_prepare_v2(database, Utf8(Query), -1, out statement, IntPtr.Zero) != 0 ||
                sqlite3_bind_int64(statement, 1, after) != 0) return result;
            while (sqlite3_step(statement) == 100)
                result.Add(new TurnFailure { ThreadId = Column(statement, 0), TurnId = Column(statement, 1),
                    Time = sqlite3_column_int64(statement, 2) });
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        finally
        {
            if (statement != IntPtr.Zero) sqlite3_finalize(statement);
            if (database != IntPtr.Zero) sqlite3_close(database);
        }
        return result;
    }

    static byte[] Utf8(string text) { return Encoding.UTF8.GetBytes(text + "\0"); }
    static string Column(IntPtr statement, int index)
    {
        int length = sqlite3_column_bytes(statement, index);
        if (length == 0) return "";
        var bytes = new byte[length];
        Marshal.Copy(sqlite3_column_text(statement, index), bytes, 0, length);
        return Encoding.UTF8.GetString(bytes);
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2(byte[] path, out IntPtr database, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(IntPtr database, byte[] sql, int count, out IntPtr statement, IntPtr tail);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_bind_int64(IntPtr statement, int index, long value);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_step(IntPtr statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_column_bytes(IntPtr statement, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_column_text(IntPtr statement, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern long sqlite3_column_int64(IntPtr statement, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(IntPtr statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr database);
}
