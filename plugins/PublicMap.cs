namespace Carbon.Plugins
{
    [Info("Public Map", "Alex", "1.0.0")]
    [Description("Tells joining players where to download the map, without a restart (tools/GoPublic.ps1 switches it)")]
    public class PublicMap : CarbonPlugin
    {
        // RCON: public.map https://.../lobby_v3.map | off | nothing = show. Not saved: a restarted server is private again.
        [ConsoleCommand("public.map")]
        private void CcMap(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            string url = arg.GetString(0, "");
            if (url == "off") World.Url = ConVar.Server.levelurl;
            else if (url != "")
            {
                // the name of the map is also the name of the save: another map would write into another save
                if (!url.StartsWith("http") || System.IO.Path.GetFileName(url) != System.IO.Path.GetFileName(ConVar.Server.levelurl)) { arg.ReplyWith("public.map: needs a http link to " + System.IO.Path.GetFileName(ConVar.Server.levelurl)); return; }
                World.Url = url;
            }
            arg.ReplyWith("public.map: " + World.Url);
        }

        private void Unload() => World.Url = ConVar.Server.levelurl;
    }
}
