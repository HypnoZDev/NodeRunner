using NodeRunner.App.Configuration;

namespace NodeRunner.App;

// First start-up: the user ticks the games they own; only those are looked for and offered afterwards.
internal sealed class OwnedGamesForm : Form
{
    private static readonly Color Back = Color.FromArgb(0x0A, 0x0E, 0x18);
    private static readonly Color Ink = Color.FromArgb(0xE8, 0xEC, 0xF4);
    private static readonly Color Faint = Color.FromArgb(0x8A, 0x94, 0xAA);
    private static readonly Color Accent = Color.FromArgb(0x4C, 0x8D, 0xFF);

    private readonly AppState _state;
    private readonly Dictionary<OwnedGame, (CheckBox Box, Label Folder)> _rows = [];
    private bool _updating;

    public OwnedGamesForm(AppState state)
    {
        _state = state;
        Text = Program.Name;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Back;
        ForeColor = Ink;
        Font = new Font("Segoe UI", 10f);

        var layout = new TableLayoutPanel
        {
            AutoSize = true,
            ColumnCount = 3,
            Padding = new Padding(24, 20, 24, 20),
            Dock = DockStyle.Fill,
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 360));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var title = new Label { Text = L("Tes jeux Rockstar"), AutoSize = true, Font = new Font("Segoe UI", 16f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 6) };
        layout.Controls.Add(title, 0, 0);
        layout.SetColumnSpan(title, 3);
        var intro = new Label
        {
            Text = L("Coche les jeux que tu possèdes : NodeRunner ne montrera qu'eux. Il cherche leur dossier tout seul ; s'il ne le trouve pas, choisis-le. Tu pourras en ajouter ou en retirer plus tard dans Paramètres > Dossiers."),
            AutoSize = true,
            MaximumSize = new Size(640, 0),
            ForeColor = Faint,
            Margin = new Padding(0, 0, 0, 14),
        };
        layout.Controls.Add(intro, 0, 1);
        layout.SetColumnSpan(intro, 3);

        int row = 2;
        foreach (var game in Enum.GetValues<OwnedGame>())
        {
            var box = new CheckBox { Text = GameName(game), AutoSize = true, Margin = new Padding(0, 8, 16, 8) };
            var folder = new Label { AutoSize = true, AutoEllipsis = true, MaximumSize = new Size(360, 0), Margin = new Padding(0, 10, 12, 8), ForeColor = Faint };
            var browse = FlatButton(L("Choisir le dossier..."), Color.FromArgb(0x1C, 0x24, 0x36));
            box.CheckedChanged += (_, _) => Ticked(game);
            browse.Click += (_, _) =>
            {
                if (Browse(this, _state, game))
                    Refresh(game, tick: true);
            };
            layout.Controls.Add(box, 0, row);
            layout.Controls.Add(folder, 1, row);
            layout.Controls.Add(browse, 2, row);
            _rows[game] = (box, folder);
            Refresh(game, tick: _state.FolderOf(game) is not null);
            row++;
        }

        var go = FlatButton(L("Continuer"), Accent);
        go.Margin = new Padding(0, 18, 0, 0);
        go.Anchor = AnchorStyles.Right;
        go.Click += (_, _) => Close();
        layout.Controls.Add(go, 2, row);
        AcceptButton = go;
        Controls.Add(layout);
    }

    // The games ticked when the window closes.
    public IEnumerable<OwnedGame> Owned => _rows.Where(r => r.Value.Box.Checked).Select(r => r.Key);

    public static string GameName(OwnedGame game) => game switch
    {
        OwnedGame.Gta5 => "Grand Theft Auto V",
        OwnedGame.Gta4 => L("Grand Theft Auto IV et ses épisodes"),
        OwnedGame.Trilogy => L("GTA III, Vice City, San Andreas (versions PC d'origine)"),
        OwnedGame.RedDead => "Red Dead Redemption",
        _ => "Manhunt 2",
    };

    // Folder picked by hand for a game; false when cancelled or when the folder does not hold the game (the user is told).
    public static bool Browse(IWin32Window? owner, AppState state, OwnedGame game)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = game switch
            {
                OwnedGame.Gta5 => L("Choisis le dossier d'installation de GTA V (celui qui contient GTA5.exe)."),
                OwnedGame.Gta4 => L("Choisis le dossier d'installation de GTA IV (celui qui contient GTAIV.exe)."),
                OwnedGame.Trilogy => L("Choisis le dossier d'un jeu de la trilogie (GTA III, Vice City ou San Andreas), ou le dossier qui les contient."),
                OwnedGame.RedDead => L("Choisis le dossier d'installation de Red Dead Redemption."),
                _ => L("Choisis le dossier d'installation de Manhunt 2 (celui qui contient Manhunt2.exe)."),
            },
            UseDescriptionForTitle = true,
            InitialDirectory = state.FolderOf(game) ?? "",
        };
        if (dialog.ShowDialog(owner) != DialogResult.OK)
            return false;
        if (state.TrySetGameFolder(game, dialog.SelectedPath))
            return true;
        MessageBox.Show(owner, L($"Ce dossier ne contient pas {GameName(game)}."), L("Dossier invalide"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return false;
    }

    // Ticking a game not found asks for its folder at once.
    private void Ticked(OwnedGame game)
    {
        if (_updating || !_rows[game].Box.Checked || _state.FolderOf(game) is not null)
            return;
        Refresh(game, tick: Browse(this, _state, game));
    }

    private void Refresh(OwnedGame game, bool tick)
    {
        var (box, label) = _rows[game];
        _updating = true;
        box.Checked = tick;
        _updating = false;
        string? folder = _state.FolderOf(game);
        label.Text = folder ?? L("Pas trouvé sur cet ordinateur");
        label.ForeColor = folder is null ? Faint : Ink;
    }

    private static Button FlatButton(string text, Color fill)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            FlatStyle = FlatStyle.Flat,
            BackColor = fill,
            ForeColor = Color.White,
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 4, 0, 4),
            Cursor = Cursors.Hand,
        };
        button.FlatAppearance.BorderColor = Color.FromArgb(0x2E, 0x3A, 0x55);
        return button;
    }
}
