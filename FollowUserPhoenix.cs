// "Follow user" without touching Discord's files: a right-click app command arrives through
// Discord's gateway, and the local Discord client is driven through its RPC pipe.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

// An error that retrying cannot fix; shown to the user.
public class FatalException : Exception { public FatalException(string message) : base(message) { } }
public class RpcException : Exception { public RpcException(string message) : base(message) { } }
public class ApiException : Exception
{
    public readonly int Status;
    public ApiException(int status, string body) : base("Discord a répondu " + status + " : " + body) { Status = status; }
}

public static class Json
{
    public static string Write(object value) { return new JavaScriptSerializer().Serialize(value); }
    public static object Read(string text)
    {
        return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(text);
    }
    public static object At(object value, params string[] path)
    {
        foreach (string key in path)
        {
            var map = value as Dictionary<string, object>;
            if (map == null || !map.TryGetValue(key, out value)) return null;
        }
        return value;
    }
    public static string Str(object value, params string[] path) { return Convert.ToString(At(value, path)); }
    public static object[] List(object value, params string[] path) { return At(value, path) as object[] ?? new object[0]; }
}

public class Config
{
    public string BotToken = "", ClientSecret = "", RefreshToken = "";

    public static string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FollowUser", "config.bin");

    public static Config Load()
    {
        try
        {
            byte[] clear = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser);
            return new JavaScriptSerializer().Deserialize<Config>(Encoding.UTF8.GetString(clear));
        }
        catch (IOException) { return new Config(); }
        catch (CryptographicException) { return new Config(); }
    }

    // Encrypted with the Windows account, because these values control the Discord app.
    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
        File.WriteAllBytes(FilePath, ProtectedData.Protect(
            Encoding.UTF8.GetBytes(Json.Write(this)), null, DataProtectionScope.CurrentUser));
    }
}

public static class Api
{
    public static string Base = "https://discord.com/api/v10";
    static readonly HttpClient Http = new HttpClient();

    public static Task<object> Bot(string token, string method, string path, object body)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), Base + path);
        if (token != null) request.Headers.TryAddWithoutValidation("Authorization", "Bot " + token);
        if (body != null) request.Content = new StringContent(Json.Write(body), Encoding.UTF8, "application/json");
        return Send(request);
    }

    public static Task<object> Token(Dictionary<string, string> form)
    {
        return Send(new HttpRequestMessage(HttpMethod.Post, Base + "/oauth2/token") { Content = new FormUrlEncodedContent(form) });
    }

    static async Task<object> Send(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", "DiscordBot (https://example.com, 1.0)");
        using (HttpResponseMessage response = await Http.SendAsync(request))
        {
            string text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) throw new ApiException((int)response.StatusCode, text);
            return text == "" ? null : Json.Read(text);
        }
    }
}

// Local connection to the running Discord client.
public class Rpc : IDisposable
{
    public static string PipePrefix = "discord-ipc-";
    readonly Dictionary<string, TaskCompletionSource<object>> pending = new Dictionary<string, TaskCompletionSource<object>>();
    readonly TaskCompletionSource<object> ready = new TaskCompletionSource<object>();
    NamedPipeClientStream pipe;
    public Action<string, object> OnEvent = delegate { };
    public Task Closed;
    public string UserId { get { return Json.Str(ready.Task.Result, "user", "id"); } }

    public static async Task<Rpc> Connect(string clientId)
    {
        var rpc = new Rpc();
        for (int i = 0; i < 10 && rpc.pipe == null; i++)
        {
            var pipe = new NamedPipeClientStream(".", PipePrefix + i, PipeDirection.InOut, PipeOptions.Asynchronous);
            try { pipe.Connect(0); rpc.pipe = pipe; }
            catch (TimeoutException) { pipe.Dispose(); }
            catch (IOException) { pipe.Dispose(); }
        }
        if (rpc.pipe == null) throw new IOException("Discord n'est pas ouvert.");
        await rpc.Write(0, new { v = 1, client_id = clientId });
        rpc.Closed = rpc.ReadLoop();
        await rpc.ready.Task;
        return rpc;
    }

    public async Task<object> Command(string cmd, object args, string evt = null)
    {
        string nonce = Guid.NewGuid().ToString();
        var reply = pending[nonce] = new TaskCompletionSource<object>();
        var message = new Dictionary<string, object> { { "cmd", cmd }, { "args", args }, { "nonce", nonce } };
        if (evt != null) message["evt"] = evt;
        await Write(1, message);
        object result = await reply.Task;
        if (Json.Str(result, "evt") == "ERROR") throw new RpcException(Json.Str(result, "data", "message"));
        return Json.At(result, "data");
    }

    Task Write(int op, object message)
    {
        byte[] body = Encoding.UTF8.GetBytes(Json.Write(message));
        byte[] frame = BitConverter.GetBytes(op).Concat(BitConverter.GetBytes(body.Length)).Concat(body).ToArray();
        return pipe.WriteAsync(frame, 0, frame.Length);
    }

    async Task<byte[]> ReadBytes(int count)
    {
        var buffer = new byte[count];
        for (int done = 0; done < count; )
        {
            int read = await pipe.ReadAsync(buffer, done, count - done);
            if (read == 0) throw new IOException("Discord s'est fermé.");
            done += read;
        }
        return buffer;
    }

    async Task ReadLoop()
    {
        Exception error = new IOException("Discord s'est fermé.");
        try
        {
            while (true)
            {
                byte[] header = await ReadBytes(8);
                int op = BitConverter.ToInt32(header, 0);
                object message = Json.Read(Encoding.UTF8.GetString(await ReadBytes(BitConverter.ToInt32(header, 4))));
                if (op == 2) { error = new FatalException("Discord refuse la connexion : " + Json.Str(message, "message")); break; }
                if (op == 3) { await Write(4, message); continue; }

                TaskCompletionSource<object> reply;
                string nonce = Json.Str(message, "nonce");
                if (nonce != "" && pending.TryGetValue(nonce, out reply)) { pending.Remove(nonce); reply.SetResult(message); }
                else if (Json.Str(message, "evt") == "READY") ready.TrySetResult(Json.At(message, "data"));
                else OnEvent(Json.Str(message, "evt"), Json.At(message, "data"));
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        ready.TrySetException(error);
        foreach (var reply in pending.Values.ToArray()) reply.TrySetException(error);
    }

    public void Dispose() { pipe.Dispose(); }
}

// Everything runs on the UI thread, so the fields need no locking.
public class Follower
{
    public const string Redirect = "http://localhost";
    public static string Gateway = "wss://gateway.discord.gg/?v=10&encoding=json";
    public static int RetryMs = 5000;

    readonly Config config;
    readonly CancellationTokenSource life = new CancellationTokenSource();
    readonly HashSet<string> subscribed = new HashSet<string>();
    Rpc rpc;
    string appId, appOwner, owner, guild;
    public string InstallUrl { get { return "https://discord.com/oauth2/authorize?client_id=" + appId + "&integration_type=1&scope=applications.commands"; } }
    public string Target;
    public bool Connected { get { return rpc != null; } }
    public Action<string> OnStatus = delegate { };
    public Action<bool> OnMenuState = delegate { };
    public Action<object[]> OnServers = delegate { };
    public Action<string> OpenUrl = url => Process.Start(url);

    public Follower(Config config) { this.config = config; }

    public async Task Run(bool firstTime)
    {
        OnStatus("Connexion...");
        while (true)
        {
            try { await Setup(firstTime); break; }
            catch (HttpRequestException) { OnStatus("Pas d'internet, nouvel essai..."); }
            await Task.Delay(RetryMs);
        }
        // Either loop only ends with an error that retrying cannot fix.
        try { await await Task.WhenAny(RunRpc(), RunGateway()); }
        finally { life.Cancel(); }
    }

    async Task Setup(bool firstTime)
    {
        object app;
        try { app = await Api.Bot(config.BotToken, "GET", "/applications/@me", null); }
        catch (ApiException error)
        {
            if (error.Status == 401) throw new FatalException("Le token du bot est incorrect.");
            throw;
        }
        appId = Json.Str(app, "id");
        appOwner = Json.Str(app, "owner", "id");
        if (Json.At(app, "redirect_uris") != null && !Json.List(app, "redirect_uris").Contains(Redirect))
            throw new FatalException("Ajoute " + Redirect + " dans OAuth2 > Redirects, puis enregistre.");
        if (!firstTime) { await ShowMenuState(); return; }

        await Api.Bot(config.BotToken, "PATCH", "/applications/@me", new
        {
            integration_types_config = new Dictionary<string, object> { { "1", new Dictionary<string, object>() } }
        });
        await Api.Bot(config.BotToken, "POST", "/applications/" + appId + "/commands",
            new { name = "Follow user", type = 2, integration_types = new[] { 1 }, contexts = new[] { 0 } });
        OpenUrl(InstallUrl);
        await ShowMenuState();
    }

    // Tells whether the right-click entry can appear: it needs the command and the app on the account.
    public async Task ShowMenuState()
    {
        object app = await Api.Bot(config.BotToken, "GET", "/applications/@me", null);
        object commands = await Api.Bot(config.BotToken, "GET", "/applications/" + appId + "/commands", null);
        bool created = (commands as object[] ?? new object[0]).Any(c => Json.Str(c, "name") == "Follow user" && Json.Str(c, "type") == "2");
        OnMenuState(created && Json.Str(app, "approximate_user_install_count") != "0");
    }

    // ---- Local Discord client ----

    async Task RunRpc()
    {
        while (true)
        {
            try
            {
                using (Rpc connection = await Rpc.Connect(appId))
                using (life.Token.Register(connection.Dispose))
                {
                    connection.OnEvent = OnRpcEvent;
                    object session = await connection.Command("AUTHENTICATE", new { access_token = await AccessToken(connection) });
                    owner = Json.Str(session, "user", "id");
                    subscribed.Clear();
                    rpc = connection;
                    await rpc.Command("SUBSCRIBE", new { }, "CHANNEL_CREATE");
                    OnServers(Json.List(await rpc.Command("GET_GUILDS", new { }), "guilds"));
                    ShowState();
                    if (Target != null) await Watch();
                    await connection.Closed;
                }
            }
            catch (IOException) { }
            catch (HttpRequestException) { }
            catch (ApiException error) { if (error.Status < 500 && error.Status != 429) throw; }
            catch (RpcException error) { throw new FatalException("Discord a refusé : " + error.Message); }
            finally { rpc = null; }
            OnStatus("En attente de Discord...");
            await Task.Delay(RetryMs, life.Token);
        }
    }

    async Task<string> AccessToken(Rpc connection)
    {
        var form = new Dictionary<string, string> { { "client_id", appId }, { "client_secret", config.ClientSecret } };
        object tokens = null;
        if (config.RefreshToken != "")
        {
            form["grant_type"] = "refresh_token";
            form["refresh_token"] = config.RefreshToken;
            try { tokens = await Api.Token(form); }
            catch (ApiException error) { if (error.Status != 400) throw; } // Expired: ask again below.
            form.Remove("refresh_token");
        }
        if (tokens == null)
        {
            OnStatus("Accepte la demande qui s'affiche dans Discord.");
            object grant;
            try { grant = await connection.Command("AUTHORIZE", new { client_id = appId, scopes = new[] { "rpc" } }); }
            catch (RpcException error)
            {
                if (!error.Message.Contains("invalid_scope")) throw;
                // Discord only grants "rpc" to the app's owner and its accepted testers.
                throw new FatalException(connection.UserId != appOwner
                    ? "L'application appartient à un autre compte que celui ouvert dans Discord. Crée-la avec ce compte, ou ajoute-le dans App Testers et accepte l'invitation."
                    : "Discord refuse la permission « rpc » à cette application. Ajoute ton compte dans App Testers, accepte l'invitation, puis réessaie.");
            }
            form["grant_type"] = "authorization_code";
            form["code"] = Json.Str(grant, "code");
            form["redirect_uri"] = Redirect;
            try { tokens = await Api.Token(form); }
            catch (ApiException error)
            {
                throw new FatalException("Vérifie le Client Secret et le redirect " + Redirect + ".\n" + error.Message);
            }
        }
        config.RefreshToken = Json.Str(tokens, "refresh_token");
        config.Save();
        return Json.Str(tokens, "access_token");
    }

    async void OnRpcEvent(string evt, object data)
    {
        try
        {
            if (Target == null || rpc == null) return;
            // The event does not say which channel was joined, so look for it.
            if (evt == "VOICE_STATE_CREATE" && Json.Str(data, "user", "id") == Target) await Join();
            if (evt == "CHANNEL_CREATE" && IsVoice(data))
            {
                string channel = Json.Str(data, "id");
                await Subscribe(channel);
                await JoinIfThere(channel);
            }
        }
        catch (Exception error) { OnStatus("Erreur : " + error.Message); }
    }

    static bool IsVoice(object channel) { string type = Json.Str(channel, "type"); return type == "2" || type == "13"; }

    async Task<string[]> VoiceChannels(string server)
    {
        object list = await rpc.Command("GET_CHANNELS", new { guild_id = server });
        return Json.List(list, "channels").Where(IsVoice).Select(c => Json.Str(c, "id")).ToArray();
    }

    public async Task<Choice[]> PeopleInVoice(string server)
    {
        var people = new List<Choice>();
        foreach (string channel in await VoiceChannels(server))
        {
            object[] states;
            try { states = Json.List(await rpc.Command("GET_CHANNEL", new { channel_id = channel }), "voice_states"); }
            catch (RpcException) { continue; } // A channel we may not see.
            foreach (object state in states)
            {
                string nick = Json.Str(state, "nick"), id = Json.Str(state, "user", "id");
                if (id != owner) people.Add(new Choice { Id = id, Name = nick != "" ? nick : Json.Str(state, "user", "username") });
            }
        }
        return people.OrderBy(p => p.Name).ToArray();
    }

    async Task Watch()
    {
        try
        {
            foreach (string channel in await VoiceChannels(guild)) await Subscribe(channel);
            await Join();
        }
        catch (RpcException error) { OnStatus("Erreur : " + error.Message); }
        catch (IOException) { } // Discord closed: RunRpc reconnects and watches again.
    }

    // shortcut: old servers stay subscribed until Discord restarts, unsubscribe if someone follows across dozens of servers.
    async Task Subscribe(string channel)
    {
        if (!subscribed.Add(channel)) return;
        try { await rpc.Command("SUBSCRIBE", new { channel_id = channel }, "VOICE_STATE_CREATE"); }
        catch (RpcException) { subscribed.Remove(channel); } // A channel we may not see.
    }

    async Task Join()
    {
        foreach (string channel in await VoiceChannels(guild))
            if (await JoinIfThere(channel)) return;
    }

    async Task<bool> JoinIfThere(string channel)
    {
        string target = Target;
        object[] people;
        try { people = Json.List(await rpc.Command("GET_CHANNEL", new { channel_id = channel }), "voice_states"); }
        catch (RpcException) { return false; }
        string[] ids = people.Select(p => Json.Str(p, "user", "id")).ToArray();
        if (target == null || target != Target || !ids.Contains(target)) return false;
        if (ids.Contains(owner)) return true;
        try { await rpc.Command("SELECT_VOICE_CHANNEL", new { channel_id = channel, force = true }); ShowState(); }
        catch (RpcException error) { OnStatus("Impossible de rejoindre : " + error.Message); }
        return true;
    }

    // Null when following has started, otherwise the reason it cannot.
    public string Follow(string target, string server)
    {
        if (rpc == null) return "Discord n'est pas encore connecté à FollowUser.";
        if (target == owner) return "Tu ne peux pas te suivre toi-même.";
        Target = target;
        guild = server;
        ShowState();
        Task ignored = Watch();
        return null;
    }

    public void Stop() { Target = null; ShowState(); }

    void ShowState()
    {
        if (rpc == null) return;
        OnStatus(Target == null ? "Prêt. Choisis quelqu'un à suivre." : "Suivi en cours.");
    }

    // ---- Right-click command ----

    async Task RunGateway()
    {
        int wait = RetryMs;
        while (true)
        {
            Stopwatch lasted = Stopwatch.StartNew();
            try { await GatewaySession(); }
            catch (WebSocketException) { }
            catch (OperationCanceledException) { }
            // Back off: Discord resets the bot token after 1000 logins in a day.
            wait = lasted.ElapsedMilliseconds > 60000 ? RetryMs : Math.Min(wait * 2, 300000);
            await Task.Delay(wait, life.Token);
        }
    }

    async Task GatewaySession()
    {
        using (var socket = new ClientWebSocket())
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(life.Token))
        {
            await socket.ConnectAsync(new Uri(Gateway), stop.Token);
            var sending = new SemaphoreSlim(1);
            object sequence = null;
            bool acknowledged = true;
            Func<int, object, Task> send = async (op, d) =>
            {
                byte[] bytes = Encoding.UTF8.GetBytes(Json.Write(new { op = op, d = d }));
                await sending.WaitAsync();
                try { await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, stop.Token); }
                finally { sending.Release(); }
            };
            Func<int, Task> heartbeat = async interval =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(interval, stop.Token);
                        if (!acknowledged) { socket.Abort(); return; }
                        acknowledged = false;
                        await send(1, sequence);
                    }
                }
                catch (Exception) { socket.Abort(); } // The read loop below reports the lost connection.
            };
            try
            {
                while (true)
                {
                    string text = await Receive(socket, stop.Token);
                    if (text == null)
                    {
                        if ((int?)socket.CloseStatus == 4004) throw new FatalException("Le token du bot est incorrect.");
                        return;
                    }
                    object message = Json.Read(text);
                    sequence = Json.At(message, "s") ?? sequence;
                    switch (Json.Str(message, "op"))
                    {
                        case "10":
                            await send(2, new { token = config.BotToken, intents = 0, properties = new { os = "windows", browser = "followuser", device = "followuser" } });
                            Task ignored = heartbeat((int)Json.At(message, "d", "heartbeat_interval"));
                            break;
                        case "11": acknowledged = true; break;
                        case "1": await send(1, sequence); break;
                        case "7": case "9": return;
                        case "0":
                            if (Json.Str(message, "t") == "INTERACTION_CREATE") OnCommand(Json.At(message, "d"));
                            break;
                    }
                }
            }
            finally { stop.Cancel(); }
        }
    }

    static async Task<string> Receive(ClientWebSocket socket, CancellationToken stop)
    {
        var buffer = new ArraySegment<byte>(new byte[16384]);
        using (var text = new MemoryStream())
            while (true)
            {
                WebSocketReceiveResult part = await socket.ReceiveAsync(buffer, stop);
                if (part.MessageType == WebSocketMessageType.Close) return null;
                text.Write(buffer.Array, 0, part.Count);
                if (part.EndOfMessage) return Encoding.UTF8.GetString(text.ToArray());
            }
    }

    async void OnCommand(object interaction)
    {
        try
        {
            string target = Json.Str(interaction, "data", "target_id"), answer;
            // Anyone may install the app, but only its owner may move the owner.
            if (rpc != null && Json.Str(interaction, "member", "user", "id") != owner) answer = "Cette application n'est pas à toi.";
            else if (target == Target) { Stop(); answer = "Tu ne suis plus <@" + target + ">."; }
            else answer = Follow(target, Json.Str(interaction, "guild_id"))
                ?? "Tu suis <@" + target + "> sur ce serveur. Refais la même chose pour arrêter.";
            await Api.Bot(null, "POST", "/interactions/" + Json.Str(interaction, "id") + "/" + Json.Str(interaction, "token") + "/callback",
                new { type = 4, data = new { content = answer, flags = 64, allowed_mentions = new { parse = new string[0] } } });
        }
        catch (Exception error) { OnStatus("Erreur : " + error.Message); }
    }
}

public class Choice
{
    public string Id, Name;
    public override string ToString() { return Name; }
}

public class PhoenixForm : Form
{
    static readonly Color Back = Color.FromArgb(30, 31, 34), Field = Color.FromArgb(56, 58, 64), Light = Color.FromArgb(242, 243, 245),
        Grey = Color.FromArgb(181, 186, 193), Blue = Color.FromArgb(88, 101, 242), Red = Color.FromArgb(218, 55, 60), Green = Color.FromArgb(35, 165, 90);

    readonly Config config = Config.Load();
    readonly Panel main = NewPanel(), setup = NewPanel();
    readonly Label dot = new Label { Text = "●", Location = new Point(20, 58), AutoSize = true, ForeColor = Grey };
    readonly Label status = new Label { Location = new Point(42, 58), Size = new Size(358, 62), ForeColor = Grey };
    readonly ComboBox servers, people;
    readonly TextBox token, secret;
    readonly Button connect, follow, activate;
    readonly Label menuOff;
    readonly LinkLabel swap;
    Follower follower;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public PhoenixForm()
    {
        Text = "Follow User";
        Font = new Font("Segoe UI", 10);
        BackColor = Back;
        ForeColor = Light;
        ClientSize = new Size(420, 470);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        Controls.Add(new Label { Text = "Follow User", Font = new Font("Segoe UI Semibold", 16), Location = new Point(16, 16), AutoSize = true });
        swap = AddLink(this, "Réglages", 320, 24, delegate { ShowSetup(!setup.Visible); });
        Controls.Add(dot);
        Controls.Add(status);
        Controls.Add(main);
        Controls.Add(setup);

        servers = AddCombo("Serveur", 0, ComboBoxStyle.DropDownList);
        people = AddCombo("Personne en vocale (ou colle son identifiant)", 72, ComboBoxStyle.DropDown);
        servers.SelectedIndexChanged += delegate { LoadPeople(); };
        AddLink(main, "Actualiser", 310, 72, delegate { LoadPeople(); });
        follow = AddButton(main, "Suivre", 150, Blue, delegate { ToggleFollow(); });
        menuOff = new Label { Text = "Le menu clic droit n'est pas activé sur ton compte.", Location = new Point(20, 222), Size = new Size(380, 24), ForeColor = Grey, Visible = false };
        main.Controls.Add(menuOff);
        activate = AddButton(main, "Activer le menu clic droit", 250, Field, delegate { if (follower != null) Process.Start(follower.InstallUrl); });
        activate.Visible = false;

        setup.Controls.Add(new Label
        {
            Location = new Point(20, 0), Size = new Size(380, 84), ForeColor = Grey, Font = new Font("Segoe UI", 9),
            Text = "1. Ouvre le portail, puis New Application.\n" +
                   "2. Page Bot : Reset Token, copie-le ci-dessous.\n" +
                   "3. Page OAuth2 : ajoute le redirect " + Follower.Redirect + " et enregistre.\n" +
                   "4. Page OAuth2 : Reset Secret, copie-le ci-dessous.",
        });
        AddButton(setup, "Ouvrir le portail", 86, Field, delegate { Process.Start("https://discord.com/developers/applications"); });
        token = AddSecret("Token du bot", 138, config.BotToken);
        secret = AddSecret("Client Secret", 200, config.ClientSecret);
        connect = AddButton(setup, "Connecter", 272, Blue, delegate
        {
            // Other credentials mean another app, so the old login no longer applies.
            bool changed = token.Text.Trim() != config.BotToken || secret.Text.Trim() != config.ClientSecret;
            config.BotToken = token.Text.Trim();
            config.ClientSecret = secret.Text.Trim();
            if (changed) config.RefreshToken = "";
            config.Save();
            Start(true);
        });

        ShowSetup(config.RefreshToken == "");
        ShowStatus(config.RefreshToken == "" ? "Pas encore configuré." : "Connexion...");
        Shown += delegate { if (config.RefreshToken != "") Start(false); };
        // Coming back from the browser: the app may have just been added.
        Activated += delegate { if (activate.Visible) RefreshMenuState(); };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1;
        DwmSetWindowAttribute(Handle, 20, ref on, 4); // Dark title bar; older Windows ignores it.
    }

    static Panel NewPanel() { return new Panel { Location = new Point(0, 125), Size = new Size(420, 340) }; }

    static Button AddButton(Control parent, string text, int y, Color color, EventHandler click)
    {
        var button = new Button { Text = text, Location = new Point(20, y), Size = new Size(380, 40), BackColor = color, ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand };
        button.FlatAppearance.BorderSize = 0;
        button.Click += click;
        parent.Controls.Add(button);
        return button;
    }

    static LinkLabel AddLink(Control parent, string text, int x, int y, EventHandler click)
    {
        var link = new LinkLabel { Text = text, Location = new Point(x, y), Size = new Size(80, 22), TextAlign = ContentAlignment.TopRight, LinkColor = Grey, ActiveLinkColor = Light, LinkBehavior = LinkBehavior.HoverUnderline };
        link.Click += click;
        parent.Controls.Add(link);
        link.BringToFront();
        return link;
    }

    ComboBox AddCombo(string label, int y, ComboBoxStyle style)
    {
        main.Controls.Add(new Label { Text = label, Location = new Point(17, y), Size = new Size(300, 22), ForeColor = Grey });
        var box = new ComboBox { Location = new Point(20, y + 26), Size = new Size(380, 28), DropDownStyle = style, FlatStyle = FlatStyle.Flat, BackColor = Field, ForeColor = Light };
        // Windows would draw the selected entry white.
        box.DrawMode = DrawMode.OwnerDrawFixed;
        box.DrawItem += (sender, e) =>
        {
            bool hovered = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
            using (var brush = new SolidBrush(hovered ? Blue : Field)) e.Graphics.FillRectangle(brush, e.Bounds);
            if (e.Index >= 0) TextRenderer.DrawText(e.Graphics, box.Items[e.Index].ToString(), box.Font, e.Bounds, Light, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        };
        main.Controls.Add(box);
        return box;
    }

    TextBox AddSecret(string label, int y, string value)
    {
        setup.Controls.Add(new Label { Text = label, Location = new Point(17, y), Size = new Size(380, 22), ForeColor = Grey });
        var box = new TextBox { Text = value, Location = new Point(20, y + 25), Size = new Size(380, 25), UseSystemPasswordChar = true, BackColor = Field, ForeColor = Light, BorderStyle = BorderStyle.FixedSingle };
        setup.Controls.Add(box);
        return box;
    }

    void ShowSetup(bool show)
    {
        setup.Visible = show;
        main.Visible = !show;
        swap.Text = show ? "Retour" : "Réglages";
    }

    void ShowStatus(string text)
    {
        bool following = follower != null && follower.Target != null;
        status.Text = text;
        dot.ForeColor = follower != null && follower.Connected ? Green : Grey;
        follow.Text = following ? "Arrêter de suivre" : "Suivre";
        follow.BackColor = following ? Red : Blue;
    }

    void ToggleFollow()
    {
        if (follower == null || !follower.Connected) { ShowStatus("Discord n'est pas encore connecté."); return; }
        if (follower.Target != null) { follower.Stop(); return; }
        var server = servers.SelectedItem as Choice;
        // Typing over a selected name clears SelectedItem, so a pasted id is read from the text.
        var chosen = people.SelectedItem as Choice;
        string id = chosen != null ? chosen.Id : people.Text.Trim();
        string problem = server == null ? "Choisis d'abord un serveur."
            : !System.Text.RegularExpressions.Regex.IsMatch(id, "^[0-9]{17,20}$") ? "Choisis quelqu'un dans la liste, ou colle son identifiant (17 à 20 chiffres)."
            : follower.Follow(id, server.Id);
        if (problem != null) ShowStatus(problem);
    }

    void ShowServers(object[] guilds)
    {
        var old = servers.SelectedItem as Choice;
        servers.Items.Clear();
        foreach (object guild in guilds) servers.Items.Add(new Choice { Id = Json.Str(guild, "id"), Name = Json.Str(guild, "name") });
        if (old != null) servers.SelectedItem = servers.Items.Cast<Choice>().FirstOrDefault(c => c.Id == old.Id);
        ShowSetup(false);
    }

    async void LoadPeople()
    {
        var server = servers.SelectedItem as Choice;
        if (server == null || follower == null || !follower.Connected) return;
        try
        {
            Choice[] found = await follower.PeopleInVoice(server.Id);
            if (servers.SelectedItem != server) return; // Another server was chosen meanwhile.
            people.Items.Clear();
            people.Text = "";
            people.Items.AddRange(found);
            if (found.Length == 0) ShowStatus("Personne en vocale sur ce serveur pour l'instant.");
        }
        catch (Exception error) { ShowStatus("Erreur : " + error.Message); }
    }

    async void RefreshMenuState()
    {
        try { if (follower != null) await follower.ShowMenuState(); }
        catch (Exception) { } // Only a hint: the next activation checks again.
    }

    async void Start(bool firstTime)
    {
        connect.Enabled = token.Enabled = secret.Enabled = false;
        follower = new Follower(config)
        {
            OnStatus = ShowStatus,
            OnMenuState = ready => menuOff.Visible = activate.Visible = !ready,
            OnServers = ShowServers,
        };
        string end;
        try { await follower.Run(firstTime); end = "Arrêté."; }
        catch (Exception error) { end = error.Message; }
        follower = null;
        ShowStatus(end);
        ShowSetup(true);
        connect.Enabled = token.Enabled = secret.Enabled = true;
    }

    [STAThread]
    static void Main()
    {
        bool first;
        using (new Mutex(true, "FollowUserPhoenix", out first))
        {
            if (!first) { MessageBox.Show("Follow User est déjà ouvert. Ferme l'autre fenêtre d'abord.", "Follow User"); return; }
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            Application.EnableVisualStyles();
            Application.Run(new PhoenixForm());
        }
    }
}
