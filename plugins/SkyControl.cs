// Requires: UiKit
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using HarmonyLib;
using Oxide.Core;
using Oxide.Core.Plugins;
using UnityEngine;

namespace Oxide.Plugins
{
    [Info("Sky Control", "Alex", "1.0.0")]
    [Description("Environment page of the build menu: own time, weather, sky and clouds per player, the server's stay as they are")]
    public class SkyControl : RustPlugin
    {
        [PluginReference] private Plugin AdminChatCommands;

        private const string Page = "environment", PatchId = "SkyControl.Alex";

        private class Param { public string Key, Label, Group, Var; public float Max; }

        private static Param P(string key, string label, string group, string var, float max = 1f) => new Param { Key = key, Label = label, Group = group, Var = "weather." + var, Max = max };

        // ten steps from 0 to Max. ponytail: the maxima are twice the game's usual value, picked without a client test
        private static readonly Param[] Params =
        {
            P("fog", "Fog", "weather", "fog"), P("fogdensity", "Fog density", "weather", "fog_multiplier", 10f), P("rain", "Rain", "weather", "rain"),
            P("rainbow", "Rainbow", "weather", "rainbow"), P("thunder", "Thunder", "weather", "thunder"), P("wind", "Wind", "weather", "wind"),
            P("brightness", "Brightness", "sky", "atmosphere_brightness", 3f), P("contrast", "Contrast", "sky", "atmosphere_contrast", 3f),
            P("direction", "Direction of light", "sky", "atmosphere_directionality"), P("mie", "Haze (Mie)", "sky", "atmosphere_mie", 4f),
            P("rayleigh", "Blue of the sky", "sky", "atmosphere_rayleigh", 4f),
            P("coverage", "Coverage", "clouds", "cloud_coverage"), P("size", "Size", "clouds", "cloud_size", 5f), P("opacity", "Opacity", "clouds", "cloud_opacity"),
            P("sharpness", "Sharpness", "clouds", "cloud_sharpness"), P("cloudlight", "Brightness", "clouds", "cloud_brightness", 3f),
            P("coloring", "Coloring", "clouds", "cloud_coloring"), P("saturation", "Saturation", "clouds", "cloud_saturation"),
            P("scattering", "Scattering", "clouds", "cloud_scattering"), P("attenuation", "Attenuation", "clouds", "cloud_attenuation"),
            P("suncolor", "Color from the sun", "clouds", "vclouds_sun_color_scale", 2f), P("mooncolor", "Color from the moon", "clouds", "vclouds_moon_color_scale", 2f)
        };

        private static readonly Dictionary<string, Dictionary<string, int>> Presets = new Dictionary<string, Dictionary<string, int>>
        {
            { "clear", new Dictionary<string, int> { { "fog", 0 }, { "rain", 0 }, { "rainbow", 0 }, { "thunder", 0 }, { "wind", 0 }, { "coverage", 0 } } },
            { "cloudy", new Dictionary<string, int> { { "fog", 0 }, { "rain", 0 }, { "rainbow", 0 }, { "thunder", 0 }, { "wind", 3 }, { "coverage", 9 } } },
            { "rain", new Dictionary<string, int> { { "fog", 1 }, { "rain", 8 }, { "rainbow", 0 }, { "thunder", 0 }, { "wind", 4 }, { "coverage", 10 } } },
            { "storm", new Dictionary<string, int> { { "fog", 2 }, { "rain", 10 }, { "rainbow", 0 }, { "thunder", 10 }, { "wind", 10 }, { "coverage", 10 } } },
            { "fog", new Dictionary<string, int> { { "fog", 10 }, { "rain", 0 }, { "rainbow", 0 }, { "thunder", 0 }, { "wind", 0 }, { "coverage", 5 } } },
            { "rainbow", new Dictionary<string, int> { { "fog", 0 }, { "rain", 0 }, { "rainbow", 10 }, { "thunder", 0 }, { "wind", 1 }, { "coverage", 3 } } }
        };

        private class Sky
        {
            public float Hour = -1f;                                       // -1 = the server's time
            public Dictionary<string, int> Steps = new Dictionary<string, int>();
        }

        private Dictionary<ulong, Sky> _skies = new Dictionary<ulong, Sky>();
        private readonly HashSet<ulong> _applied = new HashSet<ulong>();    // sees something else than the server's sky right now
        private static readonly ConcurrentDictionary<ulong, float> Hours = new ConcurrentDictionary<ulong, float>();   // read while entities are saved
        private Harmony _harmony;

        private void Init()
        {
            _skies = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, Sky>>(Name) ?? new Dictionary<ulong, Sky>();
            Hours.Clear();
            _harmony = new Harmony(PatchId);
            _harmony.Patch(AccessTools.Method(typeof(EnvSync), "Save"), postfix: new HarmonyMethod(typeof(SkyControl), nameof(SavePostfix)));
            // one cached packet for everybody would carry one player's time to all
            _harmony.Patch(AccessTools.Method(typeof(EnvSync), "CanUseNetworkCache").GetDeclaredMember(), postfix: new HarmonyMethod(typeof(SkyControl), nameof(CachePostfix)));
        }

        private void OnServerInitialized()
        {
            foreach (var player in BasePlayer.activePlayerList) ApplySky(player);
        }

        private void Unload()
        {
            Hours.Clear();
            foreach (var player in BasePlayer.activePlayerList)
                if (_applied.Contains(player.userID)) Send(player, null);
            _harmony?.UnpatchAll(PatchId);
        }

        private void OnPlayerConnected(BasePlayer player) => timer.Once(3f, () => ApplySky(player));

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            _applied.Remove(player.userID);
            float hour;
            Hours.TryRemove(player.userID, out hour);
        }

        // ---------- time: every player gets the clock's packet with his own hour ----------

        private static void CachePostfix(BaseNetworkable __instance, ref bool __result)
        {
            if (__result && __instance is EnvSync) __result = false;
        }

        private static void SavePostfix(BaseNetworkable.SaveInfo info)
        {
            float hour;
            if (info.forDisk || info.forConnection == null || info.msg?.environment == null || !Hours.TryGetValue(info.forConnection.userid, out hour)) return;
            info.msg.environment.dateTime = DateTime.FromBinary(info.msg.environment.dateTime).Date.AddHours(hour).ToBinary();
        }

        private static EnvSync Clock() => BaseNetworkable.serverEntities.OfType<EnvSync>().FirstOrDefault();

        // ---------- weather: the server's replicated variables with other values, to this one player ----------

        private static List<KeyValuePair<string, string>> Values(Sky sky)
        {
            var list = new List<KeyValuePair<string, string>>();
            foreach (var p in Params)
            {
                int step;
                string value;
                if (sky != null && sky.Steps.TryGetValue(p.Key, out step)) value = (step / 10f * p.Max).ToString("0.###", CultureInfo.InvariantCulture);
                else value = ConsoleSystem.Index.Server.Find(p.Var)?.String;
                if (value != null) list.Add(new KeyValuePair<string, string>(p.Var, value));
            }
            return list;
        }

        // null = the server's sky
        private static void Send(BasePlayer player, Sky sky)
        {
            var connection = player != null && player.net != null ? player.net.connection : null;
            if (connection == null || !connection.connected) return;
            var values = Values(sky);
            var write = Network.Net.sv.StartWrite();
            write.PacketID(Network.Message.Type.ConsoleReplicatedVars);
            write.Int32(values.Count);
            foreach (var v in values)
            {
                write.String(v.Key);
                write.String(v.Value);
            }
            write.Send(new Network.SendInfo(connection));
            Clock()?.SendAsSnapshot(connection);
        }

        // his own sky while he may build, the server's everywhere else: no noon and no missing fog in a fight.
        // AdminChatCommands calls this when the rights change.
        // ponytail: a weather variable the server changes later reaches him too, until his next change here
        private void ApplySky(BasePlayer player)
        {
            if (player == null || !player.IsConnected) return;
            Sky sky;
            bool own = _skies.TryGetValue(player.userID, out sky) && (sky.Hour >= 0f || sky.Steps.Count > 0) && MayUse(player);
            float hour;
            if (own && sky.Hour >= 0f) Hours[player.userID] = sky.Hour; else Hours.TryRemove(player.userID, out hour);
            if (own) _applied.Add(player.userID);
            else if (!_applied.Remove(player.userID)) return;
            Send(player, own ? sky : null);
        }

        private bool MayUse(BasePlayer player) => AdminChatCommands?.Call("HasBuffs", player) is true;

        // ---------- commands ----------

        [ConsoleCommand("sky.ui")]
        private void CcUi(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player == null || !MayUse(player)) return;
            Sky sky;
            if (!_skies.TryGetValue(player.userID, out sky)) _skies[player.userID] = sky = new Sky();
            int twice = player.serverInput != null && player.serverInput.IsDown(BUTTON.SPRINT) ? 2 : 1;
            if (!Change(sky, arg.GetString(0, ""), arg.GetString(1, "").ToLowerInvariant(), arg.GetInt(2, 1) > 0 ? twice : -twice)) return;
            Interface.Oxide.DataFileSystem.WriteObject(Name, _skies);
            ApplySky(player);
            if (UiKit.PageOf(player) == Page) OpenSky(player);
        }

        private static bool Change(Sky sky, string action, string what, int step)
        {
            var param = Params.FirstOrDefault(p => p.Key == what);
            switch (action)
            {
                case "time":
                    float hour;
                    if (what == "server") sky.Hour = -1f;
                    else if (float.TryParse(what, NumberStyles.Float, CultureInfo.InvariantCulture, out hour) && hour >= 0f && hour <= 24f) sky.Hour = hour % 24f;
                    else return false;
                    return true;
                case "preset":
                    Dictionary<string, int> preset;
                    if (!Presets.TryGetValue(what, out preset)) return false;
                    foreach (var pair in preset) sky.Steps[pair.Key] = pair.Value;
                    return true;
                case "step":
                    if (param == null) return false;
                    int now;
                    // the first click leaves the default: plus starts at 0, minus too
                    sky.Steps[what] = sky.Steps.TryGetValue(what, out now) ? Mathf.Clamp(now + step, 0, 10) : Mathf.Max(step, 0);
                    return true;
                case "reset":
                    if (what == "all") { sky.Hour = -1f; sky.Steps.Clear(); return true; }
                    var gone = Params.Where(p => p.Key == what || p.Group == what).ToList();
                    foreach (var p in gone) sky.Steps.Remove(p.Key);
                    return gone.Count > 0;
            }
            return false;
        }

        // ---------- page ----------

        private void OpenSky(BasePlayer player)
        {
            if (!MayUse(player)) return;
            Sky sky;
            if (!_skies.TryGetValue(player.userID, out sky)) sky = new Sky();
            Show(player, sky);
        }

        private static void Show(BasePlayer player, Sky sky) => UiKit.ShowBuild(player, Page, false, true, ui => Draw(ui, sky));

        private static void Draw(UiKit.Ui ui, Sky sky)
        {
            float hour = sky.Hour >= 0f ? sky.Hour : TOD_Sky.Instance != null ? TOD_Sky.Instance.Cycle.Hour : 12f;
            string time = ui.Strip(ui.Root, 0, 0, UiKit.BoardW, 96, "Time of day");
            ui.Text(time, 14, 26, 130, 44, Clock(hour), 32, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
            if (sky.Hour < 0f) ui.Text(time, 14, 70, 140, 18, "Server time", 12, ui.T.Muted);
            else ui.Secondary(time, 14, 70, 92, 20, "SERVER TIME", "sky.ui time server", null, 11);
            const float left = 170f, cell = 31f;
            for (int i = 0; i < 24; i++)
            {
                string color = i < Mathf.RoundToInt(hour) ? ui.T.Accent : ui.T.Fill;
                ui.Tap(time, left + i * cell, 36, cell - 2f, 28, "sky.ui time " + (i + 1) % 24, color, ui.T.FillHover, ui.T.FillPressed, 0);
            }
            ui.Panel(time, left + hour * cell - 2f, 31, 3, 38, UiKit.White);
            for (int i = 0; i <= 4; i++) ui.Text(time, left + i * 6 * cell - 30f, 70, 60, 18, (i * 6).ToString("00") + ":00", 12, ui.T.Muted, TextAnchor.MiddleCenter, UiKit.Strong);
            var spots = new[] { new[] { "DAWN", "7" }, new[] { "NOON", "12" }, new[] { "DUSK", "19" }, new[] { "NIGHT", "0" } };
            for (int i = 0; i < 4; i++)
            {
                float x = 950f + i % 2 * 122f, y = 32f + i / 2 * 30f;
                string box = ui.Pick(time, x, y, 118, 27, sky.Hour >= 0f && Mathf.Abs(sky.Hour - float.Parse(spots[i][1])) < 0.01f, "sky.ui time " + spots[i][1]);
                ui.Text(box, 0, 0, 118, 27, spots[i][0], 13, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            }

            int at = 0;
            const float wide = (UiKit.BoardW - 40f) / 6f;
            foreach (var preset in Presets)
            {
                string box = ui.Pick(ui.Root, at++ * (wide + 8f), 104, wide, 40, preset.Value.All(p => { int v; return sky.Steps.TryGetValue(p.Key, out v) && v == p.Value; }), "sky.ui preset " + preset.Key);
                ui.Text(box, 0, 0, wide, 40, preset.Key.ToUpperInvariant(), 17, ui.T.Text, TextAnchor.MiddleCenter, UiKit.Strong);
            }

            DrawGroup(ui, sky, "weather", "Weather", 0, 152, 188, 26);
            DrawGroup(ui, sky, "sky", "Sky", 0, 348, 220, 37);
            DrawGroup(ui, sky, "clouds", "Clouds", 604, 152, 416, 34.8f);
        }

        private static string Clock(float hour)
        {
            int minutes = Mathf.RoundToInt(hour * 60f) % 1440;
            return (minutes / 60).ToString("00") + ":" + (minutes % 60).ToString("00");
        }

        private static void DrawGroup(UiKit.Ui ui, Sky sky, string group, string title, float x, float y, float h, float row)
        {
            const float w = 596f;
            string card = ui.Strip(ui.Root, x, y, w, h, title);
            ui.Secondary(card, w - 88, 2, 84, 20, "RESET ALL", "sky.ui reset " + group, null, 11);
            float top = 28f;
            foreach (var p in Params.Where(p => p.Group == group))
            {
                int step;
                bool set = sky.Steps.TryGetValue(p.Key, out step);
                float b = top + (row - 22f) / 2f;
                ui.Text(card, 12, top, 150, row, p.Label, 13, ui.T.Text, TextAnchor.MiddleLeft, UiKit.Strong);
                ui.Secondary(card, 164, b, 24, 22, null, "sky.ui step " + p.Key + " -1", "minus", 10);
                for (int i = 0; i < 10; i++) ui.Panel(card, 191 + i * 25, b, 23, 22, set && i < step ? ui.T.Accent : ui.T.Fill);
                ui.Secondary(card, 442, b, 24, 22, null, "sky.ui step " + p.Key + " 1", "plus", 10);
                ui.Text(card, 472, top, 72, row, set ? step * 10 + "%" : "Default", 13, set ? ui.T.Text : ui.T.Faint, TextAnchor.MiddleCenter, UiKit.Strong);
                if (set) ui.Secondary(card, 556, b, 28, 22, null, "sky.ui reset " + p.Key, "rotate-ccw", 11);
                top += row;
            }
        }

        // ---------- checks ----------

        // RCON: one player's packet has his values and hour, everybody else's the server's, and a reset gives the server's back
        [ConsoleCommand("sky.test")]
        private void CcTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            var bad = new List<string>();
            var server = Values(null);
            if (server.Count != Params.Length) bad.Add("unknown variables: " + string.Join(" ", Params.Where(p => server.All(v => v.Key != p.Var)).Select(p => p.Var).ToArray()));
            var sky = new Sky();
            if (!Values(sky).SequenceEqual(server)) bad.Add("default differs from the server");
            Change(sky, "preset", "storm", 0);
            Change(sky, "step", "size", 1);
            var mine = Values(sky).ToDictionary(v => v.Key, v => v.Value);
            if (mine["weather.rain"] != "1" || mine["weather.fog"] != "0.2" || mine["weather.cloud_size"] != "0.5") bad.Add("own values are wrong");
            if (!Values(null).SequenceEqual(server)) bad.Add("the server's values changed");
            if (Change(sky, "time", "25", 0) || !Change(sky, "time", "3.5", 0)) bad.Add("time input");

            var clock = Clock();
            if (clock == null) bad.Add("no clock");
            else
            {
                const ulong me = 999;
                var connection = new Network.Connection { userid = me };
                Func<Network.Connection, DateTime> sent = to =>
                {
                    var info = new BaseNetworkable.SaveInfo { forConnection = to, msg = Facepunch.Pool.Get<ProtoBuf.Entity>() };
                    clock.Save(info);
                    var date = DateTime.FromBinary(info.msg.environment.dateTime);
                    info.msg.Dispose();
                    return date;
                };
                var real = TOD_Sky.Instance.Cycle.DateTime;
                Hours[me] = sky.Hour;
                if (Math.Abs(sent(connection).TimeOfDay.TotalHours - 3.5) > 0.01) bad.Add("own time not sent");
                if (Math.Abs((sent(new Network.Connection { userid = me + 1 }) - real).TotalMinutes) > 1) bad.Add("others got his time");
                if (clock.CanUseNetworkCache(connection)) bad.Add("packet is shared");
                float hour;
                Hours.TryRemove(me, out hour);
                if (Math.Abs((sent(connection) - real).TotalMinutes) > 1) bad.Add("time not put back");
            }
            Change(sky, "reset", "all", 0);
            if (sky.Hour >= 0f || !Values(sky).SequenceEqual(server)) bad.Add("reset");
            Puts("sky.test: " + (bad.Count == 0 ? "PASS, " + Params.Length + " values" : "FAIL " + string.Join(", ", bad.ToArray())));
        }

        private void OnUiPreview(BasePlayer bot, Action<string> snap)
        {
            Show(bot, new Sky());
            snap("environment-default");
            var sky = new Sky { Hour = 12f };
            Change(sky, "preset", "storm", 0);
            sky.Steps["size"] = 4;
            sky.Steps["brightness"] = 6;
            Show(bot, sky);
            snap("environment");
        }
    }
}
