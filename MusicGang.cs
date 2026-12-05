using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

sealed class MusicGang : Form
{
    static readonly Color Ink = Color.FromArgb(246, 245, 241);
    static readonly Color Muted = Color.FromArgb(165, 164, 158);
    static readonly Color Accent = Color.FromArgb(240, 210, 120);
    static readonly Color CardColor = Color.FromArgb(24, 24, 26);
    static readonly bool Installed = Path.GetFileName(Application.ExecutablePath)
        .Equals("DuckStudio.exe", StringComparison.OrdinalIgnoreCase);
    static readonly string Runtime = Installed ? AppDomain.CurrentDomain.BaseDirectory :
        Path.Combine(Path.GetTempPath(), "the-gangs-music-bot");
    static readonly string BundledNode = @"C:\Program Files\WindowsApps\OpenAI.CodexPrimaryRuntime.v26-1123-915-0_26.1123.915.0_x64__3k8sg7r9htsxt\dependencies\node\bin\node.exe";
    static readonly string TokenFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Duck Studio", "discord-token.bin");

    static readonly string LegacyTokenFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusicGang", "discord-token.bin");

    static string SavedTokenPath { get { return File.Exists(TokenFile) ? TokenFile : LegacyTokenFile; } }

    readonly string source;
    NotifyIcon startupTray;
    readonly TextBox token;
    readonly Label tokenLabel, status, roomName, volumeValue;
    readonly Button power, voice, search, pause, skip, replay, loopTrack, moveRoom;
    readonly ComboBox voiceRooms;
    readonly ListBox roomMembers;
    readonly Label membersTitle;
    readonly Dictionary<string, string[]> memberNames = new Dictionary<string, string[]>();
    bool refreshingRooms;
    readonly Dictionary<string, Image> avatars = new Dictionary<string, Image>();
    DateTime nextAvatarRefresh;
    string roomMenuKey = "", membersKey = "";
    readonly Label nowTitle, playbackTime, footerTitle, playbackState, queueCount;
    readonly ListBox queueList;
    readonly Button moveUp, moveDown, removeQueue, clearQueue, queueTab;
    string queueView = "";
    readonly VolumeSlider progress;
    int trackDuration;
    readonly PictureBox cover;
    readonly Dictionary<string, Image> thumbnails = new Dictionary<string, Image>();
    readonly HashSet<string> loadingArtwork = new HashSet<string>();
    string artId = "";
    readonly TextBox query;
    readonly FlowLayoutPanel results;
    SearchHit selectedResult;
    bool loadedDiscovery;
    readonly System.Windows.Forms.Timer warmTimer;
    string hoverId;
    readonly Label searchStatus;
    bool waitingForSearch;
    string lastVoiceMessage = "";
    readonly VolumeSlider gain;
    Process bot;
    string statusFile, pendingToken;
    string ownRoom = "-", botRoom = "-";

    MusicGang(string sourceDirectory)
    {
        source = sourceDirectory;
        Text = "Duck Studio";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        ClientSize = new Size(1100, 690);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10);
        ForeColor = Ink;
        BackColor = Color.FromArgb(10, 10, 11);
        DoubleBuffered = true;

        Controls.Add(TextLabel("Duck Studio", 28, 14, 350, 55, 31, Ink, FontStyle.Bold));
        Controls.Add(TextLabel(Installed ? "Discord Music" : "the gangs", 31, 70, 250, 21, 12, Muted, FontStyle.Regular));
        status = TextLabel("Starting…", 815, 15, 258, 29, 10, Accent, FontStyle.Bold);
        Controls.Add(status);

        var room = new Card { Bounds = new Rectangle(912, 86, 165, 488), BackColor = CardColor };
        room.Controls.Add(TextLabel("VOICE CHANNEL", 13, 17, 140, 22, 9, Muted, FontStyle.Bold));
        roomName = TextLabel("No voice channel", 13, 48, 140, 40, 13, Ink, FontStyle.Bold);
        roomName.AutoEllipsis = true;
        room.Controls.Add(roomName);
        voice = MakeButton("Join voice", 13, 100, 140, 42, Accent, Color.FromArgb(43, 32, 11));
        voice.Enabled = false;
        voice.Click += delegate { ToggleVoice(); };
        room.Controls.Add(voice);
        room.Controls.Add(TextLabel("ROOMS", 13, 156, 140, 20, 9, Muted, FontStyle.Bold));
        voiceRooms = new ComboBox { Bounds = new Rectangle(13, 181, 140, 28),
            DropDownStyle = ComboBoxStyle.DropDownList, Enabled = false, AccessibleName = "Voice rooms" };
        voiceRooms.SelectedIndexChanged += delegate { if (!refreshingRooms) RefreshRoomMembers(); };
        room.Controls.Add(voiceRooms);
        moveRoom = MakeButton("Move bot", 13, 218, 140, 36, Color.FromArgb(46, 45, 48), Ink);
        moveRoom.Enabled = false;
        moveRoom.Click += delegate {
            var target = voiceRooms.SelectedItem as VoiceRoom;
            if (target != null && botRoom != "-" && target.Id != botRoom) {
                SendTransport("move " + target.Id);
                moveRoom.Enabled = false;
                status.Text = "Moving bot…";
            }
        };
        room.Controls.Add(moveRoom);
        membersTitle = TextLabel("IN THIS ROOM", 13, 270, 140, 20, 9, Muted, FontStyle.Bold);
        room.Controls.Add(membersTitle);
        roomMembers = new ListBox { Bounds = new Rectangle(13, 296, 140, 174), BackColor = CardColor,
            ForeColor = Ink, IntegralHeight = false, BorderStyle = BorderStyle.None,
            DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 32, AccessibleName = "People in the selected voice room" };
        roomMembers.DrawItem += DrawRoomMember;
        room.Controls.Add(roomMembers);
        Controls.Add(room);

        var volume = new Card { Bounds = new Rectangle(23, 585, 1054, 85), BackColor = CardColor };
        var currentCard = new Card { Bounds = new Rectangle(23, 86, 283, 488), BackColor = CardColor };
        currentCard.Controls.Add(TextLabel("Now playing", 17, 13, 249, 37, 18, Ink, FontStyle.Bold));
        cover = new PictureBox { Bounds = new Rectangle(17, 61, 249, 269), SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.FromArgb(41, 37, 33), AccessibleName = "Track artwork" };
        cover.Paint += delegate(object sender, PaintEventArgs e) {
            if (cover.Image == null)
                using (var placeholderFont = new Font(Font.FontFamily, 25))
                    TextRenderer.DrawText(e.Graphics, "♫", placeholderFont, cover.ClientRectangle, Muted,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        };
        currentCard.Controls.Add(cover);
        nowTitle = TextLabel("Nothing playing", 17, 342, 249, 71, 17, Ink, FontStyle.Bold);
        nowTitle.AutoEllipsis = true;
        currentCard.Controls.Add(nowTitle);
        playbackState = TextLabel("Idle", 17, 416, 249, 28, 10, Muted, FontStyle.Bold);
        currentCard.Controls.Add(playbackState);
        Controls.Add(currentCard);
        footerTitle = TextLabel("Nothing playing", 19, 20, 302, 47, 12, Ink, FontStyle.Bold);
        footerTitle.AutoEllipsis = true;
        volume.Controls.Add(footerTitle);
        progress = new VolumeSlider { Bounds = new Rectangle(345, 48, 368, 18), Maximum = 1000,
            ForeColor = Accent, BackColor = CardColor, Enabled = false, AccessibleName = "Seek playback" };
        progress.SetLevel(0, false);
        progress.ValueCommitted += delegate {
            if (trackDuration > 0) SendTransport("seek " + (progress.Value * trackDuration / progress.Maximum));
        };
        volume.Controls.Add(progress);
        playbackTime = TextLabel("0:00", 345, 63, 368, 20, 10, Muted, FontStyle.Regular);
        volume.Controls.Add(playbackTime);
        replay = MakeButton("Replay", 345, 10, 88, 38, Color.FromArgb(46, 45, 48), Ink);
        loopTrack = MakeButton("L", 441, 10, 45, 38, Color.FromArgb(46, 45, 48), Ink);
        loopTrack.AccessibleName = "Repeat current song";
        pause = MakeButton("Pause", 495, 10, 103, 38, Accent, Color.FromArgb(43, 32, 11));
        skip = MakeButton("Skip", 607, 10, 106, 38, Color.FromArgb(40, 40, 43), Ink);
        replay.Enabled = loopTrack.Enabled = pause.Enabled = skip.Enabled = false;
        replay.Click += delegate { SendTransport("replay-track"); };
        loopTrack.Click += delegate { SendTransport("loop-track"); };
        pause.Click += delegate { SendTransport("pause-toggle"); };
        skip.Click += delegate { SendTransport("skip-track"); };
        volume.Controls.Add(replay);
        volume.Controls.Add(loopTrack);
        volume.Controls.Add(pause);
        volume.Controls.Add(skip);
        volume.Controls.Add(TextLabel("VOLUME", 775, 17, 140, 21, 10, Muted, FontStyle.Bold));
        volumeValue = TextLabel("100%", 968, 14, 67, 25, 15, Accent, FontStyle.Bold);
        volumeValue.TextAlign = ContentAlignment.MiddleRight;
        volume.Controls.Add(volumeValue);
        gain = new VolumeSlider { Bounds = new Rectangle(775, 42, 260, 24), Enabled = false,
            ForeColor = Accent, BackColor = CardColor, AccessibleName = "Volume" };
        gain.ValueChanged += delegate {
            volumeValue.Text = gain.Value + "%";
            WriteVolume();
        };
        volume.Controls.Add(gain);
        Controls.Add(volume);

        var searchCard = new Card { Bounds = new Rectangle(317, 86, 584, 488), BackColor = CardColor };
        searchCard.Controls.Add(TextLabel("Explore", 17, 10, 290, 44, 22, Muted, FontStyle.Bold));
        query = new TextBox { Bounds = new Rectangle(17, 60, 422, 29), MaxLength = 120,
            BackColor = Color.FromArgb(35, 34, 37), ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Segoe UI", 12), Enabled = false, AccessibleName = "Song name" };
        query.KeyDown += delegate(object sender, KeyEventArgs args) {
            if (args.KeyCode == Keys.Enter) { args.SuppressKeyPress = true; SearchYouTube(); }
        };
        searchCard.Controls.Add(query);
        search = MakeButton("Search", 450, 55, 117, 39, Accent, Color.FromArgb(43, 32, 11));
        search.Enabled = false;
        search.Click += delegate { SearchYouTube(); };
        searchCard.Controls.Add(search);
        string[] genres = { "Arabic", "Hip hop", "Chill" };
        string[] samples = { "arabic music songs", "hip hop music tracks", "chill music songs" };
        for (int i = 0; i < genres.Length; i++) {
            string sample = samples[i];
            var genre = MakeButton(genres[i], 17 + i * 102, 108, 91, 32, Color.FromArgb(50, 47, 44), Ink);
            genre.Font = new Font("Segoe UI", 10, FontStyle.Bold);
            genre.Click += delegate { query.Text = sample; SearchYouTube(); };
            searchCard.Controls.Add(genre);
        }
        results = new FlowLayoutPanel { Bounds = new Rectangle(17, 150, 550, 276), BackColor = Color.FromArgb(24, 24, 26),
            ForeColor = Ink, AutoScroll = true, WrapContents = true, AccessibleName = "YouTube results" };
        searchCard.Controls.Add(results);
        searchStatus = TextLabel("Type a song or artist", 17, 439, 366, 31, 10, Muted, FontStyle.Regular);
        searchStatus.AutoEllipsis = true;
        searchCard.Controls.Add(searchStatus);
        Controls.Add(searchCard);
        var queueCard = new Card { Bounds = searchCard.Bounds, BackColor = CardColor, Visible = false };
        queueTab = MakeButton("Up next", 447, 13, 120, 35, Color.FromArgb(48, 45, 41), Ink);
        queueTab.Click += delegate { searchCard.Hide(); queueCard.Show(); queueCard.BringToFront(); };
        searchCard.Controls.Add(queueTab);
        var backSearch = MakeButton("Search", 447, 13, 120, 35, Color.FromArgb(48, 45, 41), Ink);
        backSearch.Click += delegate { queueCard.Hide(); searchCard.Show(); };
        queueCard.Controls.Add(backSearch);
        queueCard.Controls.Add(TextLabel("Up next", 17, 10, 290, 44, 22, Ink, FontStyle.Bold));
        queueCount = TextLabel("Queue is empty", 17, 58, 550, 27, 10, Muted, FontStyle.Regular);
        queueCard.Controls.Add(queueCount);
        queueList = new ListBox { Bounds = new Rectangle(17, 94, 550, 317), BackColor = Color.FromArgb(24, 24, 26),
            ForeColor = Ink, BorderStyle = BorderStyle.None, IntegralHeight = false, AccessibleName = "Upcoming songs" };
        queueCard.Controls.Add(queueList);
        moveUp = MakeButton("Move up", 17, 435, 118, 37, Color.FromArgb(48, 45, 41), Ink);
        moveDown = MakeButton("Move down", 146, 435, 130, 37, Color.FromArgb(48, 45, 41), Ink);
        removeQueue = MakeButton("Remove", 287, 435, 116, 37, Color.FromArgb(48, 45, 41), Ink);
        clearQueue = MakeButton("Clear queue", 414, 435, 153, 37, Color.FromArgb(48, 45, 41), Ink);
        moveUp.Click += delegate { SendQueueChange("queue-up"); };
        moveDown.Click += delegate { SendQueueChange("queue-down"); };
        removeQueue.Click += delegate { SendQueueChange("queue-remove"); };
        clearQueue.Click += delegate { SendTransport("queue-clear"); };
        queueList.SelectedIndexChanged += delegate { RefreshQueueButtons(); };
        queueCard.Controls.AddRange(new Control[] { moveUp, moveDown, removeQueue, clearQueue });
        Controls.Add(queueCard);
        RefreshQueueButtons();

        tokenLabel = TextLabel("Bot token", 428, 22, 175, 19, 10, Muted, FontStyle.Regular);
        Controls.Add(tokenLabel);
        token = new TextBox { Bounds = new Rectangle(428, 46, 310, 27), UseSystemPasswordChar = true,
            AccessibleName = "Bot token", BorderStyle = BorderStyle.FixedSingle,
            BackColor = CardColor, ForeColor = Ink, Font = new Font("Segoe UI", 13) };
        Controls.Add(token);
        token.TextChanged += delegate { power.Enabled = true; };

        power = MakeButton("Start bot", 914, 45, 163, 32, Color.FromArgb(43, 42, 44), Ink);
        power.Click += delegate { if (bot == null) StartBot(); else StopBot(); };
        Controls.Add(power);

        AcceptButton = power;
        SetCredentialVisibility(!File.Exists(SavedTokenPath));
        status.Text = File.Exists(SavedTokenPath) ? "Starting…" : "Bot offline";
        if (token.Visible) ActiveControl = token;

        warmTimer = new System.Windows.Forms.Timer { Interval = 150 };
        warmTimer.Tick += delegate {
            warmTimer.Stop();
            if (bot != null && hoverId != null) {
                try { File.WriteAllText(statusFile + ".warm", hoverId); } catch (IOException) { }
            }
        };
        var poll = new System.Windows.Forms.Timer { Interval = 100 };
        poll.Tick += delegate { RefreshStatus(); };
        poll.Start();
        Shown += delegate { if (File.Exists(SavedTokenPath)) StartBot(); };
        FormClosing += delegate(object sender, FormClosingEventArgs args) {
            if (bot != null &&
                MessageBox.Show("Closing Duck Studio will stop the bot. Close the app?", "Duck Studio",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) {
                args.Cancel = true;
                return;
            }
            poll.Dispose();
            warmTimer.Dispose();
            foreach (Image avatar in avatars.Values) avatar.Dispose();
            StopBot();
        };
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (ClientRectangle.Width == 0 || ClientRectangle.Height == 0) return;
        using (var baseColor = new LinearGradientBrush(ClientRectangle,
            Color.FromArgb(20, 18, 17), Color.FromArgb(8, 8, 10), 125f))
            e.Graphics.FillRectangle(baseColor, ClientRectangle);
        PaintGlow(e.Graphics, new Rectangle(Width / 5, -Height / 2, Width, Height + 85),
            new PointF(Width * .85f, Height * .14f), Color.FromArgb(112, 107, 74, 48));
        PaintGlow(e.Graphics, new Rectangle(-Width / 3, Height / 5, Width, Height),
            new PointF(Width * .08f, Height * .63f), Color.FromArgb(55, 74, 53, 41));
    }

    static void PaintGlow(Graphics graphics, Rectangle bounds, PointF center, Color color)
    {
        using (var shape = new GraphicsPath()) {
            shape.AddEllipse(bounds);
            using (var light = new PathGradientBrush(shape)) {
                light.CenterPoint = center;
                light.CenterColor = color;
                light.SurroundColors = new[] { Color.Transparent };
                graphics.FillPath(light, shape);
            }
        }
    }

    static Label TextLabel(string text, int x, int y, int width, int height, int size, Color color, FontStyle style)
    {
        return new Label { Text = text, Bounds = new Rectangle(x, y, width, height),
            Font = new Font("Segoe UI", size, style), ForeColor = color, BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleLeft };
    }

    static Button MakeButton(string text, int x, int y, int width, int height, Color bg, Color fg)
    {
        var button = new Button { Text = text, Bounds = new Rectangle(x, y, width, height),
            BackColor = bg, ForeColor = fg, FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false,
            Font = new Font("Segoe UI", 12, FontStyle.Bold), Cursor = Cursors.Hand };
        button.FlatAppearance.BorderSize = 0;
        using (var outline = RoundedRect(new Rectangle(0, 0, width, height), height / 2 - 1))
            button.Region = new Region(outline);
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(156, 132, 78);
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(170, 145, 88);
        return button;
    }

    static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        if (bounds.Width <= 0 || bounds.Height <= 0) return path;
        radius = Math.Min(radius, Math.Min(bounds.Width, bounds.Height) / 2);
        if (radius <= 0) {
            path.AddRectangle(bounds);
            return path;
        }
        int diameter = radius * 2;
        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    sealed class Card : Panel
    {
        public int CornerRadius { get; set; }

        public Card()
        {
            CornerRadius = 20;
            DoubleBuffered = true;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (ClientRectangle.Width == 0 || ClientRectangle.Height == 0) return;
            using (var glass = new LinearGradientBrush(ClientRectangle,
                Color.FromArgb(Math.Min(255, BackColor.R + 11), Math.Min(255, BackColor.G + 18),
                    Math.Min(255, BackColor.B + 20)), BackColor, 122f))
                e.Graphics.FillRectangle(glass, ClientRectangle);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width < 4 || Height < 4) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var border = new Rectangle(1, 1, Width - 3, Height - 3);
            using (var outline = RoundedRect(border, Math.Min(CornerRadius, Math.Min(border.Width, border.Height) / 2)))
            using (var glow = new LinearGradientBrush(border, Color.FromArgb(120, 152, 142, 122),
                Color.FromArgb(40, 129, 115, 100), 92f))
            using (var pen = new Pen(glow, 1.2f)) e.Graphics.DrawPath(pen, outline);
        }
        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (Width > 32 && Height > 32) {
                using (var outline = RoundedRect(ClientRectangle, Math.Min(CornerRadius, Math.Min(Width, Height) / 2))) Region = new Region(outline);
            }
        }
    }

    sealed class VolumeSlider : Control
    {
        int value = 100;
        public event EventHandler ValueChanged, ValueCommitted;
        public int Maximum { get; set; }
        public int Value { get { return value; } }
        public VolumeSlider()
        {
            Maximum = 100;
            TabStop = true;
            AccessibleRole = AccessibleRole.Slider;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint | ControlStyles.Selectable, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int y = Height / 2;
            int x = 10 + (Width - 20) * value / Maximum;
            using (var rail = new Pen(Color.FromArgb(75, 71, 65), 7))
            using (var fill = new Pen(Enabled ? ForeColor : Color.FromArgb(100, 115, 145), 7))
            using (var thumb = new SolidBrush(fill.Color)) {
                rail.StartCap = rail.EndCap = LineCap.Round;
                fill.StartCap = fill.EndCap = LineCap.Round;
                e.Graphics.DrawLine(rail, 10, y, Width - 10, y);
                if (x > 10) e.Graphics.DrawLine(fill, 10, y, x, y);
                e.Graphics.FillEllipse(thumb, x - 8, y - 8, 16, 16);
            }
            if (Focused) ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle);
        }

        public void SetLevel(int level, bool notify)
        {
            level = Math.Max(0, Math.Min(Maximum, level));
            if (level == value) return;
            value = level;
            AccessibleDescription = (value * 100 / Maximum) + " percent";
            Invalidate();
            if (notify && ValueChanged != null) ValueChanged(this, EventArgs.Empty);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            Capture = true;
            SetLevel((int)Math.Round((e.X - 10) * (double)Maximum / (Width - 20)), true);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Capture) SetLevel((int)Math.Round((e.X - 10) * (double)Maximum / (Width - 20)), true);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            bool committed = Capture && e.Button == MouseButtons.Left;
            Capture = false;
            if (committed && ValueCommitted != null) ValueCommitted(this, EventArgs.Empty);
        }

        protected override bool IsInputKey(Keys key)
        {
            return key == Keys.Left || key == Keys.Right || key == Keys.Home || key == Keys.End ||
                base.IsInputKey(key);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            int step = Math.Max(1, Maximum / 100);
            if (e.KeyCode == Keys.Left) SetLevel(value - step, true);
            else if (e.KeyCode == Keys.Right) SetLevel(value + step, true);
            else if (e.KeyCode == Keys.Home) SetLevel(0, true);
            else if (e.KeyCode == Keys.End) SetLevel(Maximum, true);
            else return;
            if (ValueCommitted != null) ValueCommitted(this, EventArgs.Empty);
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    }

    static string GetNode()
    {
        string portable = Path.Combine(Runtime, ".node-runtime");
        if (Directory.Exists(portable)) {
            foreach (string folder in Directory.GetDirectories(portable)) {
                string exe = Path.Combine(folder, "node.exe");
                if (File.Exists(exe)) return exe;
            }
        }
        return File.Exists(BundledNode) ? BundledNode : "node.exe";
    }

    void SetCredentialVisibility(bool visible) { token.Visible = tokenLabel.Visible = visible; }

    void StartBot()
    {
        if (bot != null) return;
        string secret = token.Text.Trim();
        try {
            if (secret.Length == 0 && File.Exists(SavedTokenPath)) {
                secret = Encoding.UTF8.GetString(ProtectedData.Unprotect(
                    File.ReadAllBytes(SavedTokenPath), null, DataProtectionScope.CurrentUser));
            }
        } catch (CryptographicException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        if (secret.Length == 0) {
            SetCredentialVisibility(true);
            status.Text = "Enter your Discord bot token";
            token.Focus();
            return;
        }
        if (!Directory.Exists(Path.Combine(Runtime, @"node_modules\discord.js"))) {
            status.Text = "Bot dependencies are missing";
            return;
        }
        try {
            if (!Installed) File.Copy(Path.Combine(source, "bot.mjs"), Path.Combine(Runtime, "bot.mjs"), true);
            statusFile = Path.Combine(Runtime, "gui-" + Guid.NewGuid().ToString("N") + ".status");
            var info = new ProcessStartInfo(GetNode(), "bot.mjs") {
                WorkingDirectory = Runtime, UseShellExecute = false, CreateNoWindow = true
            };
            info.EnvironmentVariables["DISCORD_TOKEN"] = secret;
            if (!Installed) info.EnvironmentVariables["DISCORD_GUILD_ID"] = "1014293793618534400";
            info.EnvironmentVariables["MUSIC_BOT_STATUS_FILE"] = statusFile;
            info.EnvironmentVariables["MUSIC_BOT_CONTROL"] = statusFile;
            bot = Process.Start(info);
            if (bot == null) throw new InvalidOperationException();
            pendingToken = token.TextLength > 0 || SavedTokenPath == LegacyTokenFile ? secret : null;
            token.Clear();
            SetCredentialVisibility(false);
            WriteVolume();
            status.Text = "Connecting to Discord…";
            power.Text = "Stop bot";
            AcceptButton = null;
        } catch (Exception error) {
            if (!(error is IOException || error is System.ComponentModel.Win32Exception ||
                error is InvalidOperationException || error is UnauthorizedAccessException)) throw;
            Finish("Could not start the bot", false);
        }
    }

    void WriteVolume()
    {
        if (bot == null) return;
        try { File.WriteAllText(statusFile + ".gain", gain.Value.ToString()); } catch (IOException) { }
    }

    void RefreshStatus()
    {
        if (bot == null) return;
        string current = "";
        try { if (File.Exists(statusFile)) current = File.ReadAllText(statusFile).Trim(); }
        catch (IOException) { }
        if (bot.HasExited) {
            bool loginFailed = current.StartsWith("Discord login failed");
            string retryToken = loginFailed ? null : pendingToken;
            string message = loginFailed ? (current.EndsWith("TokenInvalid", StringComparison.Ordinal) ?
                "Discord rejected the bot token." : "Could not sign in to Discord.") :
                current == "Invite required" ? "Invite this bot to your Discord server first." :
                current == "Server selection required" ? "This bot is in multiple servers. Set DISCORD_GUILD_ID." :
                current.StartsWith("Command registration failed:", StringComparison.Ordinal) ?
                    "Discord setup failed (" + current.Substring("Command registration failed:".Length).Trim() + ")" :
                "The bot stopped before it was ready";
            Finish(message, loginFailed || retryToken != null);
            if (retryToken != null) token.Text = retryToken;
        } else if (current == "Ready") {
            SaveConnectedToken();
            RefreshVoice();
            RefreshSearch();
        }
    }

    void SaveConnectedToken()
    {
        if (pendingToken == null) return;
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(TokenFile));
            File.WriteAllBytes(TokenFile, ProtectedData.Protect(Encoding.UTF8.GetBytes(pendingToken),
                null, DataProtectionScope.CurrentUser));
        } catch (Exception error) {
            if (!(error is IOException || error is CryptographicException || error is UnauthorizedAccessException)) throw;
            MessageBox.Show("The bot is online, but Windows could not save the token.", "Duck Studio");
        } finally { pendingToken = null; }
    }

    sealed class VoiceRoom
    {
        public readonly string Id, Name;
        public VoiceRoom(string id, string name) { Id = id; Name = name; }
        public override string ToString() { return Name; }
    }

    void RefreshRoomMembers()
    {
        var selected = voiceRooms.SelectedItem as VoiceRoom;
        string[] names;
        if (selected == null || !memberNames.TryGetValue(selected.Id, out names)) names = new string[0];
        string key = (selected == null ? "" : selected.Id) + "\t" + string.Join("\t", names);
        if (key != membersKey) {
            membersKey = key;
            roomMembers.BeginUpdate();
            roomMembers.Items.Clear();
            for (int i = 0; i + 1 < names.Length; i += 2) {
                var member = new RoomMember(names[i], names[i + 1]);
                roomMembers.Items.Add(member);
            }
            if (names.Length == 0 && selected != null) roomMembers.Items.Add("Room is empty");
            roomMembers.EndUpdate();
        }
        if (statusFile != null && DateTime.UtcNow >= nextAvatarRefresh) {
            nextAvatarRefresh = DateTime.UtcNow.AddSeconds(1);
            foreach (object item in roomMembers.Items) {
                var member = item as RoomMember;
                if (member != null) LoadAvatar(member.Avatar);
            }
        }
        membersTitle.Text = "IN THIS ROOM" + (selected == null ? "" : "  •  " + names.Length / 2);
        moveRoom.Enabled = bot != null && botRoom != "-" && selected != null && selected.Id != botRoom &&
            !File.Exists(statusFile + ".request");
    }

    sealed class RoomMember
    {
        public readonly string Name, Avatar;
        public RoomMember(string name, string avatar) { Name = name; Avatar = avatar; }
        public override string ToString() { return Name; }
    }

    void LoadAvatar(string url)
    {
        if (string.IsNullOrEmpty(url) || avatars.ContainsKey(url)) return;
        string name;
        using (var hash = SHA256.Create())
            name = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(url)))
                .Replace("-", "").ToLowerInvariant() + ".png";
        string file = Path.Combine(statusFile + ".avatars", name);
        if (!File.Exists(file)) return;
        try {
            using (var input = File.OpenRead(file))
            using (var photo = Image.FromStream(input))
                avatars[url] = new Bitmap(photo);
            roomMembers.Invalidate();
        } catch (IOException) { }
        catch (ArgumentException) { }
    }

    void DrawRoomMember(object sender, DrawItemEventArgs args)
    {
        if (args.Index < 0) return;
        args.DrawBackground();
        var item = roomMembers.Items[args.Index];
        var member = item as RoomMember;
        var bounds = args.Bounds;
        int offset = 4;
        if (member != null) {
            var circle = new Rectangle(bounds.X + 3, bounds.Y + 4, 24, 24);
            args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Image photo;
            if (avatars.TryGetValue(member.Avatar, out photo)) {
                using (var shape = new GraphicsPath()) {
                    shape.AddEllipse(circle);
                    var oldState = args.Graphics.Save();
                    args.Graphics.SetClip(shape, CombineMode.Intersect);
                    args.Graphics.DrawImage(photo, circle);
                    args.Graphics.Restore(oldState);
                }
            } else {
                using (var placeholder = new SolidBrush(Color.FromArgb(65, 62, 58)))
                    args.Graphics.FillEllipse(placeholder, circle);
                string initial = System.Globalization.StringInfo.GetNextTextElement(member.Name);
                TextRenderer.DrawText(args.Graphics, initial, roomMembers.Font, circle, Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            offset = 34;
        }
        TextRenderer.DrawText(args.Graphics, item.ToString(), roomMembers.Font,
            new Rectangle(bounds.X + offset, bounds.Y, bounds.Width - offset - 4, bounds.Height),
            Ink, TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        args.DrawFocusRectangle();
    }

    void RefreshRoomMenu(string[] lines)
    {
        string currentRoom = botRoom == "-" ? ownRoom : botRoom;
        var channels = new List<VoiceRoom>();
        memberNames.Clear();
        roomName.Text = "No voice channel";
        for (int i = 4; i < lines.Length; i++) {
            string[] fields = lines[i].Split('\t');
            if (fields.Length < 2 || fields[0] == "Q") continue;
            var room = new VoiceRoom(fields[0], fields[1]);
            channels.Add(room);
            var names = new string[fields.Length - 2];
            Array.Copy(fields, 2, names, 0, names.Length);
            memberNames[room.Id] = names;
            if (room.Id == currentRoom) roomName.Text = room.Name;
        }
        string key = string.Join("\n", channels.ConvertAll(room => room.Id + "\t" + room.Name));
        if (key != roomMenuKey && !voiceRooms.DroppedDown) {
            var previous = voiceRooms.SelectedItem as VoiceRoom;
            string selectedId = previous == null ? currentRoom : previous.Id;
            refreshingRooms = true;
            voiceRooms.BeginUpdate();
            voiceRooms.Items.Clear();
            foreach (var room in channels) {
                int index = voiceRooms.Items.Add(room);
                if (room.Id == selectedId) voiceRooms.SelectedIndex = index;
            }
            if (voiceRooms.SelectedIndex < 0 && voiceRooms.Items.Count > 0) voiceRooms.SelectedIndex = 0;
            voiceRooms.EndUpdate();
            refreshingRooms = false;
            roomMenuKey = key;
        }
        voiceRooms.Enabled = voiceRooms.Items.Count > 0 && !File.Exists(statusFile + ".request");
        RefreshRoomMembers();
    }

    void RefreshVoice()
    {
        try {
            string file = statusFile + ".voice";
            if (!File.Exists(file)) return;
            string[] lines = File.ReadAllText(file).Split('\n');
            if (lines.Length < 4) return;
            RefreshPlayer(lines[3]);
            botRoom = lines[0];
            ownRoom = lines[2];
            RefreshRoomMenu(lines);
            RefreshQueue(lines);
            bool joined = botRoom != "-";
            bool pending = File.Exists(statusFile + ".request");
            voice.Enabled = !pending && (joined || ownRoom != "-");
            gain.Enabled = true;
            if (pending) return;
            if (lines[1] != lastVoiceMessage) {
                lastVoiceMessage = lines[1];
                if (lastVoiceMessage.StartsWith("Starting:", StringComparison.Ordinal) ||
                    lastVoiceMessage.StartsWith("Added to queue:", StringComparison.Ordinal) ||
                    lastVoiceMessage == "The queue is full." ||
                    lastVoiceMessage.StartsWith("No next song.", StringComparison.Ordinal) ||
                    lastVoiceMessage.StartsWith("Join the bot", StringComparison.Ordinal) ||
                    lastVoiceMessage.StartsWith("Couldn't play", StringComparison.Ordinal))
                    searchStatus.Text = lastVoiceMessage;
                if (lastVoiceMessage.StartsWith("Couldn't play", StringComparison.Ordinal)) playbackState.Text = "Playback failed";
            }
            voice.Text = joined ? "Leave voice" : "Join voice";
            voice.BackColor = joined ? Color.FromArgb(45, 43, 39) : Accent;
            voice.ForeColor = joined ? Ink : Color.FromArgb(43, 32, 11);
            status.Text = lines[1].StartsWith("Couldn't", StringComparison.Ordinal) ? lines[1] :
                (joined ? "Online  •  In voice" : (ownRoom == "-" ? "Online  •  Enter a voice channel" : "Online  •  Ready to join"));
        } catch (IOException) { }
    }

    async void LoadArtwork(string id)
    {
        if (id.Length != 11 || thumbnails.ContainsKey(id) || !loadingArtwork.Add(id)) return;
        try {
            Uri image = new Uri("https://i.ytimg.com/vi/" + id + "/mqdefault.jpg");
            using (var web = new WebClient()) {
                var bytes = await web.DownloadDataTaskAsync(image);
                if (IsDisposed) return;
                using (var input = new MemoryStream(bytes))
                using (var bitmap = Image.FromStream(input))
                    thumbnails[id] = new Bitmap(bitmap);
            }
            if (artId == id) cover.Image = thumbnails[id];
            foreach (Control tile in results.Controls) tile.Invalidate();
            while (thumbnails.Count > 40) {
                string remove = null;
                foreach (string key in thumbnails.Keys) { if (key != artId) { remove = key; break; } }
                if (remove == null) break;
                thumbnails[remove].Dispose();
                thumbnails.Remove(remove);
            }
        } catch (WebException) { }
        catch (ArgumentException) { }
        finally { loadingArtwork.Remove(id); }
    }

    void ClearResults()
    {
        while (results.Controls.Count > 0) results.Controls[0].Dispose();
        selectedResult = null;
    }

    void AddSearchTile(SearchHit hit)
    {
        var tile = new Button {
            Width = 166, Height = 139, Margin = new Padding(0, 0, 9, 9),
            AccessibleName = hit.Title, FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.BottomLeft
        };
        tile.FlatAppearance.BorderSize = 0;
        var enqueue = MakeButton("+", 129, 10, 29, 27, Color.FromArgb(50, 46, 39), Ink);
        enqueue.AccessibleName = "Add to queue: " + hit.Title;
        var hint = new ToolTip();
        hint.SetToolTip(enqueue, "Add to queue");
        enqueue.Disposed += delegate { hint.Dispose(); };
        enqueue.Click += delegate { RequestSong(hit, true); };
        tile.Controls.Add(enqueue);
        tile.Paint += delegate(object sender, PaintEventArgs args) {
            var bounds = tile.ClientRectangle;
            bool selected = selectedResult == hit;
            using (var background = new SolidBrush(selected ? Color.FromArgb(65, 56, 35) : Color.FromArgb(33, 33, 35)))
                args.Graphics.FillRectangle(background, bounds);
            var imageBounds = new Rectangle(7, 7, 152, 84);
            Image image;
            if (thumbnails.TryGetValue(hit.Id, out image)) args.Graphics.DrawImage(image, imageBounds);
            else using (var empty = new SolidBrush(Color.FromArgb(48, 44, 38)))
                args.Graphics.FillRectangle(empty, imageBounds);
            var flags = TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;
            TextRenderer.DrawText(args.Graphics, hit.Title, Font, new Rectangle(8, 96, 150, 20), Ink, flags);
            TextRenderer.DrawText(args.Graphics, hit.Details, Font, new Rectangle(8, 117, 150, 17), Muted, flags);
            if (tile.Focused) ControlPaint.DrawFocusRectangle(args.Graphics, bounds);
        };
        tile.MouseEnter += delegate { hoverId = hit.Id; warmTimer.Start(); };
        tile.MouseLeave += delegate { warmTimer.Stop(); hoverId = null; };
        tile.Click += delegate {
            selectedResult = hit;
            foreach (Control item in results.Controls) item.Invalidate();
            PlaySelected();
        };
        results.Controls.Add(tile);
    }

    static string Clock(int seconds) {
        return (seconds / 60) + ":" + (seconds % 60).ToString("00");
    }

    void RefreshPlayer(string line)
    {
        var fields = line.Split('\t');
        bool loaded = fields.Length >= 5;
        string id = loaded ? fields[0] : "";
        if (id != artId) {
            artId = id;
            Image art;
            cover.Image = thumbnails.TryGetValue(id, out art) ? art : null;
            if (id.Length > 0) LoadArtwork(id);
            cover.Invalidate();
        }
        footerTitle.Text = nowTitle.Text = loaded ? fields[1] : "Nothing playing";
        bool playable = loaded && (fields[2] == "playing" || fields[2] == "paused");
        pause.Text = loaded && fields[2] == "paused" ? "Resume" : "Pause";
        if (loaded) playbackState.Text = fields[2] == "playing" ? "Playing" : fields[2] == "paused" ? "Paused" : "Loading audio…";
        else if (!lastVoiceMessage.StartsWith("Couldn\u0027t play", StringComparison.Ordinal)) playbackState.Text = "Idle";
        pause.Enabled = playable;
        replay.Enabled = loopTrack.Enabled = skip.Enabled = loaded;
        bool repeating = loaded && fields.Length > 5 && fields[5] == "track";
        loopTrack.BackColor = repeating ? Accent : Color.FromArgb(46, 45, 48);
        loopTrack.ForeColor = repeating ? Color.FromArgb(43, 32, 11) : Ink;
        loopTrack.AccessibleDescription = repeating ? "On" : "Off";
        int elapsed = 0, duration = 0;
        if (loaded) {
            int.TryParse(fields[3], out elapsed);
            int.TryParse(fields[4], out duration);
        }
        trackDuration = Math.Min(duration, 1800);
        progress.Enabled = playable && trackDuration > 0;
        if (!progress.Capture)
            progress.SetLevel(trackDuration > 0 ? elapsed * progress.Maximum / trackDuration : 0, false);
        int shownPosition = progress.Capture ? progress.Value * trackDuration / progress.Maximum : elapsed;
        playbackTime.Text = trackDuration > 0 ? Clock(shownPosition) + "  /  " + Clock(trackDuration) : Clock(elapsed);
    }

    void SendTransport(string command)
    {
        if (bot == null) return;
        try {
            string request = statusFile + ".request";
            if (File.Exists(request)) return;
            File.WriteAllText(request + ".tmp", command);
            File.Move(request + ".tmp", request);
        } catch (IOException) { status.Text = "Could not send the player request"; }
    }

    sealed class SearchHit
    {
        public readonly string Id;
        public readonly string Title, Details;
        public SearchHit(string id, string label) {
            Id = id;
            int split = label.IndexOf(" • ", StringComparison.Ordinal);
            Title = split < 0 ? label : label.Substring(0, split);
            Details = split < 0 ? "YouTube" : label.Substring(split + 3);
        }
        public override string ToString() { return Title; }
    }

    void SearchYouTube()
    {
        if (bot == null || !query.Enabled || waitingForSearch) return;
        string text = query.Text.Trim();
        if (text.Length == 0) { searchStatus.Text = "Type a song or artist"; return; }
        try {
            string path = statusFile + ".search";
            File.Delete(statusFile + ".results");
            File.WriteAllText(path + ".tmp", text);
            File.Move(path + ".tmp", path);
            waitingForSearch = true;
            ClearResults();
            search.Enabled = false;
            searchStatus.Text = "Searching YouTube…";
        } catch (IOException) { searchStatus.Text = "Could not start the search"; }
    }

    void RefreshSearch()
    {
        query.Enabled = true;
        search.Enabled = !waitingForSearch;
        if (!loadedDiscovery) {
            loadedDiscovery = true;
            query.Text = "chill music songs";
            SearchYouTube();
        }
        if (!waitingForSearch) return;
        try {
            string path = statusFile + ".results";
            if (!File.Exists(path)) return;
            string[] lines = File.ReadAllLines(path);
            File.Delete(path);
            waitingForSearch = false;
            search.Enabled = true;
            if (lines.Length == 0 || lines[0] != "ok") {
                searchStatus.Text = "YouTube search failed. Try again.";
                return;
            }
            for (int i = 1; i < lines.Length; i++) {
                int split = lines[i].IndexOf('\t');
                if (split > 0) {
                    var hit = new SearchHit(lines[i].Substring(0, split), lines[i].Substring(split + 1));
                    AddSearchTile(hit);
                    LoadArtwork(hit.Id);
                }
            }
            searchStatus.Text = results.Controls.Count == 0 ? "No results found" : "Click to play  •  + adds to the queue";
        } catch (IOException) { }
    }

    void PlaySelected() { RequestSong(selectedResult, false); }

    void RequestSong(SearchHit hit, bool enqueue)
    {
        if (bot == null || hit == null) return;
        try {
            string request = statusFile + ".request";
            if (File.Exists(request)) return;
            File.WriteAllText(request + ".tmp", (enqueue ? "enqueue " : "play ") + hit.Id);
            File.Move(request + ".tmp", request);
            lastVoiceMessage = "";
            searchStatus.Text = enqueue ? "Adding to queue…" : "Starting playback…";
        } catch (IOException) { searchStatus.Text = "Could not start the song"; }
    }

    sealed class QueueSong
    {
        public readonly string Id, Name;
        public QueueSong(string id, string name) { Id = id; Name = name; }
        public override string ToString() { return Name; }
    }

    void RefreshQueue(string[] lines)
    {
        var items = new List<QueueSong>();
        var keys = new List<string>();
        for (int i = 4; i < lines.Length; i++) {
            if (!lines[i].StartsWith("Q\t", StringComparison.Ordinal)) continue;
            var fields = lines[i].Split(new[] { '\t' }, 3);
            if (fields.Length != 3) continue;
            items.Add(new QueueSong(fields[1], fields[2]));
            keys.Add(lines[i]);
        }
        string view = string.Join("\n", keys);
        if (view == queueView) return;
        queueView = view;
        var selected = queueList.SelectedItem as QueueSong;
        queueList.BeginUpdate();
        queueList.Items.Clear();
        foreach (var item in items) {
            int index = queueList.Items.Add(item);
            if (selected != null && selected.Id == item.Id) queueList.SelectedIndex = index;
        }
        queueList.EndUpdate();
        queueCount.Text = items.Count == 0 ? "Queue is empty" : items.Count + (items.Count == 1 ? " song queued" : " songs queued");
        queueTab.Text = items.Count == 0 ? "Up next" : "Up next (" + items.Count + ")";
        RefreshQueueButtons();
    }

    void RefreshQueueButtons()
    {
        int index = queueList.SelectedIndex;
        moveUp.Enabled = index > 0;
        moveDown.Enabled = index >= 0 && index + 1 < queueList.Items.Count;
        removeQueue.Enabled = index >= 0;
        clearQueue.Enabled = queueList.Items.Count > 0;
    }

    void SendQueueChange(string operation)
    {
        var selected = queueList.SelectedItem as QueueSong;
        if (selected != null) SendTransport(operation + " " + selected.Id);
    }

    void ToggleVoice()
    {
        bool leaving = botRoom != "-";
        if (bot == null || (!leaving && ownRoom == "-")) return;
        try {
            string request = statusFile + ".request";
            if (File.Exists(request)) return;
            File.WriteAllText(request + ".tmp", leaving ? "leave" : "join " + ownRoom);
            File.Move(request + ".tmp", request);
            voice.Enabled = false;
            voice.Text = leaving ? "Leaving…" : "Joining…";
        } catch (IOException) { status.Text = "Could not send the voice request"; }
    }

    void StopBot()
    {
        if (bot == null) return;
        try { if (!bot.HasExited) { bot.Kill(); bot.WaitForExit(1500); } }
        catch (InvalidOperationException) { }
        if (bot.HasExited) {
            try {
                foreach (string audio in Directory.GetFiles(Path.GetTempPath(), "duck-studio-" + bot.Id + "-*.audio")) {
                    try { File.Delete(audio); } catch (IOException) { }
                }
            } catch (IOException) { }
        }
        Finish("Bot offline", false);
    }

    void Finish(string message, bool promptForToken)
    {
        if (bot != null) bot.Dispose();
        bot = null;
        if (statusFile != null) {
            foreach (string suffix in new[] { "", ".voice", ".request", ".request.tmp", ".gain", ".warm", ".search", ".search.tmp", ".results", ".results.tmp", ".timing" }) {
                try { File.Delete(statusFile + suffix); } catch (IOException) { }
            }
        }
        if (statusFile != null) {
            string avatarDirectory = statusFile + ".avatars";
            try {
                if (Directory.Exists(avatarDirectory)) {
                    foreach (string file in Directory.GetFiles(avatarDirectory)) File.Delete(file);
                    Directory.Delete(avatarDirectory);
                }
            } catch (IOException) { }
        }
        statusFile = pendingToken = null;
        waitingForSearch = false;
        lastVoiceMessage = "";
        query.Enabled = search.Enabled = false;
        ClearResults();
        loadedDiscovery = false;
        RefreshPlayer("");
        RefreshQueue(new string[0]);
        searchStatus.Text = "Type a song or artist";
        botRoom = ownRoom = "-";
        roomMenuKey = membersKey = "";
        nextAvatarRefresh = DateTime.MinValue;
        memberNames.Clear();
        voiceRooms.Items.Clear();
        roomMembers.Items.Clear();
        voiceRooms.Enabled = moveRoom.Enabled = false;
        membersTitle.Text = "IN THIS ROOM";
        SetCredentialVisibility(promptForToken || !File.Exists(SavedTokenPath));
        status.Text = message;
        roomName.Text = "No voice channel";
        voice.Text = "Join voice";
        voice.Enabled = gain.Enabled = false;
        power.Text = "Start bot";
        AcceptButton = power;
    }

    void EnableStartupTray()
    {
        var menu = new ContextMenuStrip();
        EventHandler open = delegate {
            ShowInTaskbar = true;
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        };
        menu.Items.Add("Open Duck Studio", null, open);
        menu.Items.Add("Exit", null, delegate { Close(); });
        startupTray = new NotifyIcon {
            Icon = Icon ?? SystemIcons.Application, Text = "Duck Studio", ContextMenuStrip = menu, Visible = true
        };
        startupTray.DoubleClick += open;
        Shown += delegate {
            if (!File.Exists(SavedTokenPath)) return;
            BeginInvoke((Action)delegate { ShowInTaskbar = false; Hide(); });
        };
        Resize += delegate {
            if (WindowState == FormWindowState.Minimized) { ShowInTaskbar = false; Hide(); }
        };
        FormClosed += delegate { startupTray.Dispose(); menu.Dispose(); };
    }

    [STAThread]
    static void Main(string[] args)
    {
        bool first;
        using (var instance = new Mutex(true, @"Local\MusicGangTheGangs", out first)) {
            if (!first) return;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool background = Installed && args.Length == 1 && args[0] == "--background";
            var window = new MusicGang(args.Length == 1 && !background ? args[0] : AppDomain.CurrentDomain.BaseDirectory);
            if (background) window.EnableStartupTray();
            Application.Run(window);
        }
    }
}
