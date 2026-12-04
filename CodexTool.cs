using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--tray-hook")
        {
            ApprovalMarker.HandleHook();
            return;
        }
        if (args.Length > 0 && args[0] == "--apply-update")
        {
            UpdatePackage.Apply(args);
            return;
        }
        bool updated = args.Length == 2 && args[0] == "--updated";
        if (updated) Task.Run(() => UpdatePackage.CleanHelper(args[1]));
        if (Array.IndexOf(args, "--status") >= 0)
        {
            var snapshot = new SessionActivity().Read();
            using (var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)))
            {
                output.WriteLine(snapshot.Limits);
                foreach (var turn in snapshot.Turns)
                    output.WriteLine(turn.Project + " | " + turn.Started + " | " + turn.Work + " | " +
                        turn.ModelLabel + " | " + turn.ActiveAgents);
            }
            return;
        }

        bool first;
        using (var mutex = new Mutex(true, @"Local\CodexRPC.Tray", out first))
        {
            if (!first)
            {
                if (!updated) MessageBox.Show("Сначала выйди из запущенного Codex Tool или Codex RPC.", "Codex Tool");
                return;
            }
            Application.EnableVisualStyles();
            using (var tray = new Tray(Array.IndexOf(args, "--no-autostart") < 0))
            {
                if (Array.IndexOf(args, "--settings") >= 0) tray.OpenDashboard();
                Application.Run(tray);
            }
        }
    }
}

sealed class Tray : ApplicationContext
{
    const string CodexArtworkUrl = "https://cdn.discordapp.com/app-icons/1576673497202163781/d3c9fd872c3bde0c63943fb1fdd45976.png";
    const string ModelArtworkUrl = "https://raw.githubusercontent.com/AfonasGa/CodexTool/main/chatgpt-white.png";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string StartupApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    const string SettingsKey = @"Software\CodexTool";
    const string LegacyKey = @"Software\CodexRPC";
    const string AppName = "Codex Tool";
    const string DownloadUrl = "https://github.com/AfonasGa/CodexTool/releases/latest/download/CodexTool.exe";
    readonly NotifyIcon icon;
    readonly TrayStateIcons faces = new TrayStateIcons(SystemInformation.SmallIconSize);
    readonly TraySignals signals = new TraySignals();
    readonly Queue<TrayMoment> activityHistory = new Queue<TrayMoment>();
    readonly Func<bool> codexRunning;
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1000 };
    readonly SessionActivity sessions = new SessionActivity();
    readonly KeepAwake wake = new KeepAwake();
    Telegram telegram = new Telegram();
    string telegramStatus = "";
    bool sendingTelegram;
    int notificationCount;
    bool wakeNotification;
    DateTime lastResume;
    DateTime? sleepAfter;
    string sleepStatus = "";
    DiscordPipe discord;
    bool busy;
    bool paused;
    bool stopping;
    string published;
    DateTime nextPublish;
    DateTime nextProject;
    int projectIndex;
    string projectList;
    readonly Control dispatcher = new Control();
    Dashboard dashboard;
    PresenceOptions options = new PresenceOptions();
    ActivitySnapshot latest = new ActivitySnapshot { Turns = new Turn[0], Limits = "" };
    string status;
    bool startup;
    DateTime? exitAt;
    DateTime checkedAfter;
    DateTime panelUsed;
    bool checkingUpdates;
    bool manualUpdate;
    string updateMessage = "";
    DownloadedUpdate pendingUpdate;
    TrayFace? currentFace;

    sealed class TrayMoment
    {
        public string Face { get; set; }
        public string Label { get; set; }
        public long Time { get; set; }
    }

    public Tray(bool registerStartup, Func<bool> codexRunning = null)
    {
        this.codexRunning = codexRunning ?? IsCodexRunning;
        bool running = this.codexRunning();
        icon = new NotifyIcon { Icon = faces[TrayFace.Closed] };
        icon.BalloonTipClicked += (sender, args) => OpenDashboard();
        icon.MouseClick += (sender, args) =>
        {
            if (args.Button == MouseButtons.Left || args.Button == MouseButtons.Right) OpenDashboard();
        };
        dispatcher.CreateControl();
        try
        {
            using (var own = Registry.CurrentUser.OpenSubKey(SettingsKey))
            using (var previous = own == null ? Registry.CurrentUser.OpenSubKey(LegacyKey) : null)
            using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                var settings = own ?? previous;
                telegram = Telegram.Read(own);
                startup = run != null && Equals(run.GetValue(AppName), StartupCommand) && !StartupBlocked();
                paused = settings != null && Equals(settings.GetValue("Paused"), 1);
                var saved = settings == null ? null : settings.GetValue("PresenceOptions") as string;
                if (saved != null)
                {
                    options = new JavaScriptSerializer().Deserialize<PresenceOptions>(saved) ?? options;
                    options.Rotation = Math.Max(10, Math.Min(120, options.Rotation));
                }
                if (previous != null && registerStartup)
                {
                    using (var migrated = Registry.CurrentUser.CreateSubKey(SettingsKey))
                    {
                        migrated.SetValue("PresenceOptions", new JavaScriptSerializer().Serialize(options));
                        migrated.SetValue("Paused", paused ? 1 : 0, RegistryValueKind.DWord);
                        migrated.SetValue("StartupDisabled", previous.GetValue("StartupDisabled", 0), RegistryValueKind.DWord);
                    }
                }
                if (registerStartup && !string.Equals(Convert.ToString(settings == null ? null : settings.GetValue("StartupDisabled")), "1"))
                    SetStartup(true);
            }
        }
        catch (Exception error) { StartupError(error); }
        RefreshFace(running, latest);
        ShowStatus(running ? "Подключение к Discord…" : "Codex закрыт");
        icon.Visible = true;
        timer.Tick += Update;
        timer.Start();
        SystemEvents.PowerModeChanged += PowerModeChanged;
    }

    void SetStartup(bool enabled, bool report = true)
    {
        try
        {
            using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
            using (var settings = Registry.CurrentUser.CreateSubKey(SettingsKey))
            {
                if (enabled)
                {
                    if (!Equals(run.GetValue(AppName), StartupCommand)) run.SetValue(AppName, StartupCommand);
                    run.DeleteValue("Codex RPC", false);
                    if (!report && StartupBlocked())
                        using (var approved = Registry.CurrentUser.OpenSubKey(StartupApprovedKey, true))
                            if (approved != null) approved.DeleteValue(AppName, false);
                }
                else run.DeleteValue(AppName, false);
                startup = enabled && !StartupBlocked();
                settings.SetValue("StartupDisabled", enabled ? 0 : 1, RegistryValueKind.DWord);
            }
        }
        catch (Exception error) { if (!report) throw; StartupError(error); }
    }

    static string StartupCommand { get { return "\"" + Application.ExecutablePath + "\""; } }

    static bool StartupBlocked()
    {
        using (var approved = Registry.CurrentUser.OpenSubKey(StartupApprovedKey))
        {
            var value = approved == null ? null : approved.GetValue(AppName) as byte[];
            return value != null && value.Length > 0 && (value[0] & 1) != 0;
        }
    }

    string StartupStatus()
    {
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
        {
            var command = run == null ? null : run.GetValue(AppName);
            if (command == null) return "Автозагрузка выключена.";
            if (!Equals(command, StartupCommand)) return "Автозагрузка указывает на другую копию. Включи её для этой версии.";
            if (StartupBlocked()) return "Автозагрузка отключена в Windows. Включи переключатель, чтобы восстановить её.";
            return "Windows запустит эту копию при входе.";
        }
    }

    static void StartupError(Exception error)
    {
        MessageBox.Show("Не удалось изменить автозагрузку.\n" + error.Message, AppName,
            MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    async void Update(object sender, EventArgs args)
    {
        if (exitAt.HasValue && DateTime.UtcNow >= exitAt.Value) { ExitThread(); return; }
        if (busy || stopping) return;
        busy = true;
        try
        {
            CheckForUpdate();
            bool running = codexRunning();
            wake.Set(running && (options.KeepAwake || options.KeepDisplayOn), running && options.KeepDisplayOn);
            if (!running)
            {
                sleepAfter = null;
                Disconnect(true);
                latest = new ActivitySnapshot { Turns = new Turn[0], Limits = "" };
                RefreshFace(false, latest);
                if (ApplyPendingUpdate()) return;
                ShowStatus("Codex закрыт");
                return;
            }
            var snapshot = await Task.Run(() => sessions.Read());
            if (stopping) return;
            latest = snapshot;
            RefreshFace(true, snapshot);
            HandleCompletion(snapshot);
            if (await SleepIfReady()) return;
            if (snapshot.Turns.Length == 0 && !sleepAfter.HasValue && ApplyPendingUpdate()) return;
            if (paused)
            {
                ShowStatus("На паузе");
                return;
            }
            var now = DateTime.UtcNow;
            var turns = snapshot.Turns;
            string list = string.Join("\n", turns.Select(turn => turn.Folder ?? turn.Id));
            if (list != projectList)
            {
                projectList = list;
                projectIndex = 0;
                nextProject = now.AddSeconds(options.Rotation);
            }
            else if (turns.Length > 1 && now >= nextProject)
            {
                projectIndex = (projectIndex + 1) % turns.Length;
                nextProject = now.AddSeconds(options.Rotation);
            }
            if (discord == null || !discord.Connected)
            {
                Disconnect(false);
                var connection = await Task.Run(() => DiscordPipe.Connect());
                if (stopping || paused)
                {
                    if (connection != null) connection.Dispose();
                    return;
                }
                discord = connection;
                if (discord == null)
                {
                    ShowStatus("Ожидание Discord");
                    return;
                }
            }

            var activity = BuildPresence(snapshot, projectIndex, options);
            string key = new JavaScriptSerializer().Serialize(activity);
            if (key != published && (activity == null || now >= nextPublish))
            {
                if (activity != null || published != null) discord.SetActivity(activity);
                published = key;
                nextPublish = now.AddSeconds(5);
            }
            ShowStatus(turns.Length == 0 ? "Ожидает задачу" : "Активных проектов: " + turns.Length);
        }
        catch (Exception)
        {
            Disconnect(false);
            ShowStatus("Не удалось обновить статус");
        }
        finally { busy = false; }
    }

    static bool IsCodexRunning()
    {
        foreach (var name in new[] { "codex", "codex-x86_64-pc-windows-msvc", "codex-aarch64-pc-windows-msvc" })
        {
            var processes = System.Diagnostics.Process.GetProcessesByName(name);
            foreach (var process in processes) process.Dispose();
            if (processes.Length > 0) return true;
        }
        return false;
    }

    void RefreshFace(bool running, ActivitySnapshot snapshot)
    {
        var face = signals.Evaluate(running, snapshot.Turns.Length > 0, snapshot.Approval,
            snapshot.Success, snapshot.Error, DateTime.UtcNow);
        if (currentFace == face) return;
        currentFace = face;
        string label = TraySignals.Label(face);
        icon.Icon = faces[face];
        icon.Text = AppName + " · " + label;
        activityHistory.Enqueue(new TrayMoment { Face = TrayStateIcons.Key(face), Label = label,
            Time = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
        if (activityHistory.Count > 10) activityHistory.Dequeue();
        if (options.TrayNotifications && (face == TrayFace.Success || face == TrayFace.Error || face == TrayFace.Approval))
            icon.ShowBalloonTip(4500, AppName, label, face == TrayFace.Error ? ToolTipIcon.Error :
                face == TrayFace.Approval ? ToolTipIcon.Warning : ToolTipIcon.Info);
    }

    void HandleCompletion(ActivitySnapshot snapshot)
    {
        if (snapshot.Completed > 0 && telegram.Enabled)
        {
            notificationCount += snapshot.Completed;
            SendTelegram(false);
        }
        if (!options.SleepAfterTask || snapshot.Turns.Length > 0)
        {
            sleepAfter = null;
            sleepStatus = "";
        }
        else if (snapshot.Completed > 0)
        {
            sleepAfter = DateTime.UtcNow.AddMinutes(1);
            sleepStatus = "Сон через минуту бездействия.";
        }
    }

    void PowerModeChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode != PowerModes.Resume) return;
        try { dispatcher.BeginInvoke(new Action(QueueResume)); }
        catch (InvalidOperationException) { }
    }

    void QueueResume()
    {
        if (stopping || !options.TelegramResume || !telegram.Configured ||
            DateTime.UtcNow < lastResume.AddSeconds(30)) return;
        lastResume = DateTime.UtcNow;
        wakeNotification = true;
        SendTelegram(false);
    }

    async Task<bool> SleepIfReady()
    {
        if (!sleepAfter.HasValue || DateTime.UtcNow < sleepAfter.Value || !KeepAwake.UserIdle() || sendingTelegram)
            return false;
        sleepAfter = null;
        sleepStatus = "";
        wake.Set(false, false);
        bool slept = await Task.Run(() => KeepAwake.Sleep());
        if (!slept) sleepStatus = "Windows отклонила переход в сон.";
        return true;
    }

    async void SendTelegram(bool test)
    {
        if (sendingTelegram || !telegram.Configured) return;
        int count = telegram.Enabled ? notificationCount : 0;
        bool resumed = options.TelegramResume && wakeNotification;
        if (!test && count == 0 && !resumed) return;
        sendingTelegram = true;
        telegramStatus = "Отправляем сообщение…";
        var target = telegram;
        if (!test)
        {
            notificationCount = 0;
            wakeNotification = false;
        }
        try
        {
            string completion = count == 0 ? "" : count == 1 ? "Codex завершил задачу." :
                "Codex завершил задачи. Количество: " + count;
            string message = test ? "Codex Tool: Telegram подключён." :
                (resumed ? "Windows вышла из сна.\n" + completion : completion).TrimEnd();
            await Task.Run(() => target.Send(message));
            telegramStatus = "Сообщение отправлено.";
        }
        catch (Exception) { telegramStatus = "Telegram не принял сообщение. Проверь токен, User ID и нажми Start в боте."; }
        finally { sendingTelegram = false; }
        if (!stopping && (notificationCount > 0 || wakeNotification)) SendTelegram(false);
    }

    async void CheckForUpdate(bool manual = false)
    {
        if (manual) manualUpdate = true;
        if (checkingUpdates || pendingUpdate != null || (!manual && (!options.AutoUpdate || DateTime.UtcNow < checkedAfter))) return;
        checkingUpdates = true;
        updateMessage = "Проверяем GitHub Releases…";
        checkedAfter = DateTime.UtcNow.AddHours(6);
        try
        {
            var download = await Task.Run(() => UpdatePackage.DownloadNewVersion());
            if ((options.AutoUpdate || manualUpdate) && !stopping) pendingUpdate = download;
            else UpdatePackage.Delete(download == null ? null : download.Path);
            updateMessage = pendingUpdate == null ? "У тебя последняя версия." :
                "Обновление скачано. Закрой панель, чтобы установить его после завершения задач.";
            if (pendingUpdate == null) manualUpdate = false;
        }
        catch (Exception)
        {
            checkedAfter = DateTime.UtcNow.AddHours(1);
            updateMessage = "Не удалось проверить обновления. Попробуй ещё раз.";
            manualUpdate = false;
        }
        finally { checkingUpdates = false; }
    }

    bool ApplyPendingUpdate()
    {
        if ((!options.AutoUpdate && !manualUpdate) || pendingUpdate == null || DateTime.UtcNow < panelUsed.AddSeconds(10)) return false;
        try
        {
            UpdatePackage.Launch(pendingUpdate, Application.ExecutablePath);
            pendingUpdate = null;
            ExitThread();
            return true;
        }
        catch (Exception)
        {
            UpdatePackage.Delete(pendingUpdate.Path);
            pendingUpdate = null;
            manualUpdate = false;
            updateMessage = "Не удалось установить обновление.";
            return false;
        }
    }

    public void OpenDashboard()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(DashboardUrl()) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            MessageBox.Show("Не удалось открыть настройки.\n" + error.Message, AppName,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    string DashboardUrl()
    {
        panelUsed = DateTime.UtcNow;
        if (dashboard == null)
            dashboard = new Dashboard((route, body) =>
                (string)dispatcher.Invoke(new Func<string>(() => DashboardRequest(route, body))));
        return dashboard.Url;
    }

    string DashboardRequest(string route, string body)
    {
        panelUsed = DateTime.UtcNow;
        var json = new JavaScriptSerializer();
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey))
            startup = run != null && Equals(run.GetValue(AppName), StartupCommand) && !StartupBlocked();
        if (route == "/api/update") CheckForUpdate(true);
        if (route == "/api/tray-hooks")
        {
            try
            {
                bool changed = TrayHookSetup.Install(Application.ExecutablePath);
                return json.Serialize(new { message = (changed ? "Хуки подключены. " : "Хуки уже подключены. ") +
                    "Проверь и разреши их в Codex." });
            }
            catch (Exception error)
            {
                if (!(error is IOException || error is UnauthorizedAccessException ||
                    error is ArgumentException || error is InvalidOperationException)) throw;
                return json.Serialize(new { error = "Не удалось обновить hooks.json. Проверь формат файла и права на запись." });
            }
        }
        if (route == "/api/telegram-test")
        {
            if (!telegram.Configured) return json.Serialize(new { error = "Сначала сохрани токен и User ID." });
            SendTelegram(true);
        }
        if (route == "/api/exit")
        {
            exitAt = DateTime.UtcNow.AddMilliseconds(300);
            return "{}";
        }
        if (route == "/api/settings")
        {
            var data = json.Deserialize<DashboardSettings>(body);
            if (data == null || data.Options == null || data.Options.Rotation < 10 || data.Options.Rotation > 120)
                throw new ArgumentException("Invalid settings.");
            Telegram nextTelegram = telegram;
            if (data.Telegram != null)
            {
                try { nextTelegram = telegram.Change(data.Telegram.Enabled, data.Telegram.UserId, data.Telegram.Token, data.Telegram.Remove); }
                catch (ArgumentException error) { return json.Serialize(new { error = error.Message }); }
            }
            if (data.Options.TelegramResume && !nextTelegram.Configured)
            {
                if (data.Telegram != null && data.Telegram.Remove) data.Options.TelegramResume = false;
                else return json.Serialize(new { error = "Для уведомлений о пробуждении сохрани токен и User ID." });
            }
            if (data.Startup != startup) SetStartup(data.Startup, false);
            using (var settings = Registry.CurrentUser.CreateSubKey(SettingsKey))
            {
                settings.SetValue("PresenceOptions", json.Serialize(data.Options), RegistryValueKind.String);
                settings.SetValue("Paused", data.Paused ? 1 : 0, RegistryValueKind.DWord);
                nextTelegram.Save(settings);
            }
            telegram = nextTelegram;
            if (!telegram.Enabled) notificationCount = 0;
            if (!data.Options.TelegramResume) wakeNotification = false;
            if (options.Rotation != data.Options.Rotation)
                nextProject = DateTime.UtcNow.AddSeconds(data.Options.Rotation);
            if (options.AutoUpdate != data.Options.AutoUpdate)
            {
                if (data.Options.AutoUpdate) checkedAfter = DateTime.MinValue;
                else if (!manualUpdate)
                {
                    UpdatePackage.Delete(pendingUpdate == null ? null : pendingUpdate.Path);
                    pendingUpdate = null;
                }
            }
            options = data.Options;
            if (paused != data.Paused)
            {
                paused = data.Paused;
                if (paused) Disconnect(true);
            }
        }
        int current = latest.Turns.Length == 0 ? 0 : projectIndex % latest.Turns.Length;
        var turn = latest.Turns.Length == 0 ? null : latest.Turns[current];
        return json.Serialize(new {
            status, startup, paused, options, current, checkingUpdates, updateMessage, startupStatus = StartupStatus(),
            tray = activityHistory.Reverse().ToArray(),
            sleepStatus,
            telegram = new { telegram.Enabled, telegram.UserId, telegram.Configured, status = telegramStatus, sending = sendingTelegram },
            awake = wake.Active,
            version = typeof(Tray).Assembly.GetName().Version.ToString(3),
            projects = latest.Turns.Select(project => project.Project).ToArray(),
            live = turn == null ? null : new { project = turn.Project, work = turn.Work, model = turn.ModelLabel,
                agents = turn.ActiveAgents, started = turn.Started, limits = latest.Limits }
        });
    }

    sealed class DashboardSettings
    {
        public bool Startup { get; set; }
        public bool Paused { get; set; }
        public PresenceOptions Options { get; set; }
        public TelegramSettings Telegram { get; set; }
    }

    sealed class TelegramSettings
    {
        public bool Enabled { get; set; }
        public string UserId { get; set; }
        public string Token { get; set; }
        public bool Remove { get; set; }
    }

    static Dictionary<string, object> BuildPresence(ActivitySnapshot snapshot, int index, PresenceOptions options)
    {
        var activity = new Dictionary<string, object> {
            { "instance", false },
            { "buttons", new[] { new { label = "Скачать Codex Tool", url = DownloadUrl } } }
        };
        if (snapshot.Turns.Length == 0)
        {
            if (!options.Idle) return null;
            activity["details"] = "Ожидает задачу";
            if (options.Limits && snapshot.Limits.Length > 0) activity["state"] = "Осталось: " + snapshot.Limits;
            return activity;
        }
        var turn = snapshot.Turns[index];
        string position = options.Project && snapshot.Turns.Length > 1
            ? " [" + (index + 1) + "/" + snapshot.Turns.Length + "]" : "";
        var work = options.File ? turn.Work : "Работает над задачей";
        activity["details"] = options.Project ? TrimText(turn.Project, 52) + position + " · " + TrimText(work, 60) : TrimText(work, 96);
        string limits = options.Limits && snapshot.Limits.Length > 0 ? "Осталось: " + snapshot.Limits : "";
        string model = options.Model ? (string.IsNullOrEmpty(turn.ModelLabel) ? "Модель: нет данных" : "Модель: " + turn.ModelLabel) : "";
        string agents = options.Agents ? "Субагенты: " + turn.ActiveAgents : "";
        string metadata = string.Join(" · ", new[] { TrimText(model, 65), agents }.Where(part => part.Length > 0));
        var assets = new Dictionary<string, object> { { "large_image", CodexArtworkUrl } };
        if (options.Badge && metadata.Length > 0)
        {
            assets["small_image"] = ModelArtworkUrl;
            assets["small_text"] = metadata;
        }
        var state = string.Join(" · ", new[] { options.Badge ? "" : metadata, limits }.Where(part => part.Length > 0));
        if (state.Length > 0) activity["state"] = TrimText(state, 125);
        activity["assets"] = assets;
        if (options.Timer) activity["timestamps"] = new { start = turn.Started };
        return activity;
    }

    static string TrimText(string value, int max)
    {
        if (value.Length <= max) return value;
        var starts = StringInfo.ParseCombiningCharacters(value);
        int end = starts.TakeWhile(start => start < max).Last();
        return value.Substring(0, end) + "…";
    }

    void ShowStatus(string text)
    {
        if (status == text) return;
        status = text;
    }

    void Disconnect(bool clear)
    {
        if (discord != null)
        {
            try { if (clear && discord.Connected) discord.SetActivity(null); }
            catch (IOException) { }
            catch (InvalidOperationException) { }
            finally { discord.Dispose(); }
        }
        discord = null;
        published = null;
        nextPublish = DateTime.MinValue;
    }

    protected override void ExitThreadCore()
    {
        stopping = true;
        timer.Stop();
        wake.Dispose();
        Disconnect(true);
        icon.Visible = false;
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.PowerModeChanged -= PowerModeChanged;
            timer.Dispose();
            icon.Dispose();
            if (dashboard != null) dashboard.Dispose();
            UpdatePackage.Delete(pendingUpdate == null ? null : pendingUpdate.Path);
            dispatcher.Dispose();
            faces.Dispose();
        }
        base.Dispose(disposing);
    }
}

sealed class DiscordPipe : IDisposable
{
    const string ClientId = "1576673497202163781";
    readonly NamedPipeClientStream pipe;
    readonly object writeLock = new object();
    volatile bool closed;
    public bool Connected { get { return !closed && pipe.IsConnected; } }

    DiscordPipe(NamedPipeClientStream pipe) { this.pipe = pipe; }

    public static DiscordPipe Connect()
    {
        for (int index = 0; index < 10; index++)
        {
            var client = new DiscordPipe(new NamedPipeClientStream(".", "discord-ipc-" + index,
                PipeDirection.InOut, PipeOptions.Asynchronous));
            try
            {
                client.pipe.Connect(70);
                client.Send(0, new { v = 1, client_id = ClientId });
                var ready = client.ReadReady();
                if (ready.Wait(1500) && ready.Result)
                {
                    client.Listen();
                    return client;
                }
            }
            catch (TimeoutException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (AggregateException) { }
            client.Dispose();
        }
        return null;
    }

    public static object Value(Dictionary<string, object> item, string key)
    {
        object value;
        return item != null && item.TryGetValue(key, out value) ? value : null;
    }

    async Task<bool> ReadReady()
    {
        try
        {
            while (Connected)
            {
                var frame = await ReadFrame().ConfigureAwait(false);
                if (frame.Item1 == 3) Send(4, frame.Item2);
                if (frame.Item1 == 2 || Equals(Value(frame.Item2, "evt"), "ERROR")) return false;
                if (frame.Item1 == 1 && Equals(Value(frame.Item2, "evt"), "READY")) return true;
            }
        }
        catch (IOException) { }
        catch (InvalidOperationException) { }
        return false;
    }

    async void Listen()
    {
        try
        {
            while (Connected)
            {
                var frame = await ReadFrame().ConfigureAwait(false);
                if (frame.Item1 == 3) Send(4, frame.Item2);
                if (frame.Item1 == 2 || Equals(Value(frame.Item2, "evt"), "ERROR")) break;
            }
        }
        catch (IOException) { }
        catch (InvalidOperationException) { }
        finally { Dispose(); }
    }

    async Task<Tuple<int, Dictionary<string, object>>> ReadFrame()
    {
        var header = await ReadBytes(8).ConfigureAwait(false);
        int length = BitConverter.ToInt32(header, 4);
        if (length < 0 || length > 1048576) throw new IOException("Invalid Discord IPC frame");
        var body = await ReadBytes(length).ConfigureAwait(false);
        try
        {
            return Tuple.Create(BitConverter.ToInt32(header, 0),
                new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(body)));
        }
        catch (ArgumentException error) { throw new IOException("Invalid Discord IPC JSON", error); }
        catch (InvalidOperationException error) { throw new IOException("Invalid Discord IPC JSON", error); }
    }

    async Task<byte[]> ReadBytes(int size)
    {
        var buffer = new byte[size];
        for (int offset = 0; offset < size;)
        {
            int count = await pipe.ReadAsync(buffer, offset, size - offset).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
            offset += count;
        }
        return buffer;
    }

    void Send(int opcode, object message)
    {
        var body = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(message));
        var frame = new byte[8 + body.Length];
        Buffer.BlockCopy(BitConverter.GetBytes(opcode), 0, frame, 0, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(body.Length), 0, frame, 4, 4);
        Buffer.BlockCopy(body, 0, frame, 8, body.Length);
        lock (writeLock) pipe.Write(frame, 0, frame.Length);
    }

    public void SetActivity(Dictionary<string, object> activity)
    {
        using (var process = System.Diagnostics.Process.GetCurrentProcess())
            Send(1, new { cmd = "SET_ACTIVITY", args = new { pid = process.Id, activity }, nonce = Guid.NewGuid() });
    }

    public void Dispose()
    {
        if (closed) return;
        closed = true;
        pipe.Dispose();
    }
}
