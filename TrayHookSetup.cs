using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

static class TrayHookSetup
{
    const string Marker = "Codex Tool tray signal";

    public static bool Install(string executable)
    {
        var json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
        var path = Path.Combine(ApprovalMarker.CodexHome, "hooks.json");
        string original = File.Exists(path) ? File.ReadAllText(path) : null;
        var document = original == null ? new Dictionary<string, object>() :
            json.Deserialize<Dictionary<string, object>>(original);
        if (document == null) throw new InvalidDataException("hooks.json должен содержать объект JSON.");
        object entry;
        if (!document.TryGetValue("hooks", out entry))
            document["hooks"] = entry = new Dictionary<string, object>();
        var hooks = entry as Dictionary<string, object>;
        if (hooks == null) throw new InvalidDataException("Поле hooks в hooks.json должно быть объектом.");

        string script = "& '" + executable.Replace("'", "''") + "' --tray-hook";
        string command = "powershell.exe -NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        bool changed = false;
        foreach (var name in new[] { "PermissionRequest", "PostToolUse", "Stop", "Interrupt", "UserPromptSubmit" })
        {
            var groups = new List<object>();
            if (hooks.TryGetValue(name, out entry))
            {
                var existing = entry as IList;
                if (existing == null) throw new InvalidDataException("Настройка " + name + " должна быть списком.");
                groups.AddRange(existing.Cast<object>());
            }
            var owned = groups.Where(group => OwnCommand(group) != null).ToArray();
            if (owned.Length == 1 && OwnCommand(owned[0]) == command) continue;
            foreach (var group in owned) groups.Remove(group);
            groups.Add(new {
                hooks = new[] { new { type = "command", command, timeout = 5, statusMessage = Marker } }
            });
            hooks[name] = groups;
            changed = true;
        }
        if (!changed) return false;
        Directory.CreateDirectory(ApprovalMarker.CodexHome);
        string suffix = Guid.NewGuid().ToString("N");
        string temporary = path + ".tmp-" + suffix;
        try
        {
            File.WriteAllText(temporary, json.Serialize(document), new UTF8Encoding(false));
            if (original == null) File.Move(temporary, path);
            else
            {
                if (File.ReadAllText(path) != original)
                    throw new IOException("hooks.json изменился во время записи. Нажми кнопку ещё раз.");
                File.Replace(temporary, path, path + ".before-codex-tool-" + suffix + ".bak");
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return true;
    }

    static string OwnCommand(object group)
    {
        var handlers = DiscordPipe.Value(group as Dictionary<string, object>, "hooks") as IList;
        if (handlers == null || handlers.Count != 1) return null;
        var hook = handlers[0] as Dictionary<string, object>;
        return Equals(DiscordPipe.Value(hook, "statusMessage"), Marker)
            ? DiscordPipe.Value(hook, "command") as string : null;
    }
}
