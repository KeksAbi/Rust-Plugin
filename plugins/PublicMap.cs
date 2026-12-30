namespace Carbon.Plugins
{
    [Info("Public Map", "Alex", "1.2.0")]
    [Description("Tells joining players where to download the map, without a restart (tools/GoPublic.ps1 switches it). While closed only the owner gets in")]
    public class PublicMap : CarbonPlugin
    {
        // RCON: public.map https://.../lobby_v3.map | on (friends got the map as a file) | off | nothing = show. Not saved: a restarted server is private again.
        [ConsoleCommand("public.map")]
        private void CcMap(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            string url = arg.GetString(0, "");
            if (url == "off" || url == "on") { World.Url = ConVar.Server.levelurl; _files = url == "on"; }
            else if (url != "")
            {
                // the name of the map is also the name of the save: another map would write into another save
                if (!url.StartsWith("http") || System.IO.Path.GetFileName(url) != System.IO.Path.GetFileName(ConVar.Server.levelurl)) { arg.ReplyWith("public.map: needs a http link to " + System.IO.Path.GetFileName(ConVar.Server.levelurl)); return; }
                World.Url = url;
            }
            arg.ReplyWith("public.map: " + World.Url + (Open ? " (open)" : " (closed)"));
        }

        private static bool _files;     // open without a download: the game takes the map from its maps folder when it has the file
        private static bool Open => _files || (World.Url ?? "").StartsWith("http");

        // the owner from users.cfg, not those who got admin from /admin give
        private static bool IsHead(ulong id) => ServerUsers.Is(id, ServerUsers.UserGroup.Owner) && !(ServerUsers.Get(id).notes ?? "").StartsWith("giveadmin by");

        // closed: nobody else gets in, whatever way he comes (home network, Tailscale, tunnel)
        private object CanClientLogin(Network.Connection connection) => Check(connection.userid, Open);

        private static object Check(ulong id, bool open) => open || IsHead(id) ? null : (object)"This server is private at the moment.";

        // RCON: nothing is saved
        [ConsoleCommand("public.test")]
        private void CcTest(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            const ulong owner = 76561190000000001UL, given = 76561190000000002UL, friend = 76561190000000003UL;
            bool ok;
            try
            {
                ServerUsers.Set(owner, ServerUsers.UserGroup.Owner, "TestOwner", "owner", -1L);
                ServerUsers.Set(given, ServerUsers.UserGroup.Owner, "TestGiven", "giveadmin by TestOwner", -1L);
                ok = Check(owner, false) == null && Check(given, false) != null && Check(friend, false) != null && Check(friend, true) == null;
            }
            finally { ServerUsers.Remove(owner); ServerUsers.Remove(given); }
            int heads = 0;
            foreach (var user in ServerUsers.GetAll(ServerUsers.UserGroup.Owner)) if (IsHead(user.steamid)) heads++;
            Puts("public.test: " + (ok ? "PASS" : "FAIL") + ", now " + (Open ? "open for everybody" : "closed, only " + heads + " owner(s) get in"));
        }

        private void Unload() => World.Url = ConVar.Server.levelurl;
    }
}
