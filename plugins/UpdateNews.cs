using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Oxide.Core;
using Oxide.Core.Plugins;

namespace Oxide.Plugins
{
    [Info("UpdateNews", "Alex", "1.0.0")]
    [Description("Tells everybody in the chat when a plugin was updated, with the lines of News when they are new")]
    public class UpdateNews : RustPlugin
    {
        private const float Wait = 5f;          // several plugins copied together are one message
        private const int MaxLines = 7;

        // What players read after an update, one line each. It stands here and not in a text file, so it arrives with the plugins (/ver update).
        private static readonly string[] News =
        {
            "Fixed: a hidden item piled up in the inventory of builders, more of them the longer you played",
            "Symmetry: no copy of a wall ends up in a frame that stands half a wall higher or lower, and 4-WAY is now called 4-SIDED",
            "New tab Footprints in the build menu (/footprints): upload a footprint like a 2x2, others add whole bases on it with photos and tips",
            "Build plots: you start in a black suit, your own clothes stay on if you wear any. /suit dresses your whole team",
            "Bases of every player go to GitHub by themselves (everybody can see them there, without your name) and come to you on every server",
            "Bases: names of beds, turrets, cameras and shops and settings of electric parts are saved with a base",
            "Bases: boxes, lockers, beds and elevators no longer vanish while a base is loading",
            "Crafting several pieces at once: all of them are done right away",
            "Symmetry: a copy with nothing under it is left out right away, before it vanishes later",
            "Symmetry: name one bed and the others get the name too, teammates' beds beside them as well, N becomes S on the other side",
            "Plots: up to 3 at once, each with its own grade, skin and symmetry. /plots shows them, fly over or /home 2",
            "Modules: they snap to your base where you look, R turns by 90 degrees, E locks it so you can move it tile by tile",
            "Bases: all saves of one building are one entry with versions, and a load says which part is missing and where",
            "Autofill: boxes you place or spray into an ammo, guns ... box are filled, lockers too; /easybox get ammo fills any box you hit",
            "Phases: start a new base while the old one still stands on your plot, the old one is left out by itself",
            "Bases and modules you save go to GitHub by themselves and come from there every 10 minutes (only who may /ver update, /ver auto switches it)",
            "Hammer: left click upgrades to your building grade, off in the menu under Building grade"
        };

        private class Data
        {
            public Dictionary<string, string> Files = new Dictionary<string, string>();     // plugin -> fingerprint of the source everybody knows about
            public string Notes = "";
        }

        private Data _data = new Data();
        private Timer _soon;

        private void Init() => _data = Interface.Oxide.DataFileSystem.ReadObject<Data>("UpdateNews") ?? _data;

        private void OnServerInitialized() => Soon();

        private void OnPluginLoaded(Plugin plugin) => Soon();

        private void Soon()
        {
            _soon?.Destroy();
            _soon = timer.Once(Wait, Look);
        }

        private void Look()
        {
            string dir = Interface.Oxide.PluginDirectory;
            var now = new Dictionary<string, string>();
            var titles = new Dictionary<string, string>();
            foreach (var file in Directory.GetFiles(dir, "*.cs"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                var plugin = plugins.Find(name);
                if (plugin == null || !plugin.IsLoaded) continue;       // does not compile: it counts once it runs
                now[name] = Print(File.ReadAllText(file));
                titles[name] = plugin.Title;
            }
            string notes = string.Join("\n", News);
            string text = Message(_data, now, titles, notes);
            foreach (var x in now) _data.Files[x.Key] = x.Value;
            if (text != null) _data.Notes = notes;
            Interface.Oxide.DataFileSystem.WriteObject("UpdateNews", _data);
            if (text == null) return;
            PrintToChat(text);
            Puts(text);
        }

        // null = nothing to tell: a restart, a reload without a change, or the very first look
        private static string Message(Data known, Dictionary<string, string> now, Dictionary<string, string> titles, string notes)
        {
            if (known.Files.Count == 0) return null;
            var changed = now.Where(x => { string old; return !known.Files.TryGetValue(x.Key, out old) || old != x.Value; }).Select(x => titles[x.Key]).OrderBy(x => x).ToList();
            if (changed.Count == 0) return null;
            string head = "<color=#7ed957>Server updated:</color>";
            if (notes == "" || notes == known.Notes) return head + " " + string.Join(", ", changed);
            return head + "\n" + string.Join("\n", notes.Split('\n').Where(l => l.Trim() != "").Take(MaxLines).Select(l => "- " + l.Trim()));
        }

        private static string Print(string source)
        {
            using (var md5 = System.Security.Cryptography.MD5.Create()) return BitConverter.ToString(md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(source.Replace("\r", ""))));
        }

        [ConsoleCommand("news.test")]
        private void CmdTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var problems = new List<string>();
            Action<bool, string> check = (ok, what) => { if (!ok) problems.Add(what); };
            var titles = new Dictionary<string, string> { { "A", "Plugin A" }, { "B", "Plugin B" } };
            var known = new Data { Notes = "old" };
            var now = new Dictionary<string, string> { { "A", "1" }, { "B", "1" } };
            check(Message(known, now, titles, "new") == null, "the first look tells something");
            known.Files = new Dictionary<string, string>(now);
            check(Message(known, now, titles, "new") == null, "a reload without a change tells something");
            now["B"] = "2";
            string plain = Message(known, now, titles, "old") ?? "", noted = Message(known, now, titles, "one\n\ntwo") ?? "";
            check(plain.EndsWith("Plugin B") && !plain.Contains("Plugin A"), "names: " + plain);
            check(noted.EndsWith("- one\n- two"), "notes: " + noted);
            check(Print("a\r\nb") == Print("a\nb") && Print("a") != Print("b"), "fingerprint");
            Puts("news.test: " + (problems.Count == 0 ? "PASS" : string.Join("; ", problems)));
        }
    }
}
