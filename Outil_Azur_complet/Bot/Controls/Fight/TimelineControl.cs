using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Outil_Azur_complet.Bot.Controls.Banner;
using Tool_BotProtocol.Game.Accounts;
using Tool_BotProtocol.Game.Combats;

namespace Outil_Azur_complet.Bot.Controls.Fight
{
    /// <summary>Un portrait de la ligne de temps (instantané pour le dessin, les infobulles et les tests).</summary>
    public sealed class TimelineEntry
    {
        internal TimelineEntry(int id, CombatFighter fighter, Rectangle bounds, bool current, bool highlighted)
        {
            FighterId = id; Bounds = bounds; IsCurrent = current; IsHighlighted = highlighted;
            if (fighter == null) { Name = "Combattant #" + id.ToString(CultureInfo.InvariantCulture); Team = -1; Life = MaximumLife = ActionPoints = MovementPoints = -1; return; }
            Name = string.IsNullOrEmpty(fighter.Name) ? "Combattant #" + id.ToString(CultureInfo.InvariantCulture) : fighter.Name;
            Gfx = fighter.Gfx; Team = fighter.Team; Life = fighter.Life; MaximumLife = fighter.MaximumLife;
            ActionPoints = fighter.ActionPoints; MovementPoints = fighter.MovementPoints; IsInvisible = fighter.IsInvisible; IsDead = fighter.IsDead;
            IsSummoned = fighter.IsSummoned; SummonerId = fighter.SummonerId; Level = fighter.Level;
        }
        public int FighterId { get; }
        public string Name { get; }
        public int Gfx { get; }
        public int Team { get; }
        public int Life { get; }
        public int MaximumLife { get; }
        public int ActionPoints { get; }
        public int MovementPoints { get; }
        public bool IsInvisible { get; }
        public bool IsDead { get; }
        /// <summary>Invoqué (<c>isSummoned</c> du client) : portrait réduit à 80 %, posé sur le fond des invocations.</summary>
        public bool IsSummoned { get; }
        /// <summary>Invocateur annoncé par <c>GA;180</c>, <c>181</c> ou <c>780</c> ; 0 sinon.</summary>
        public int SummonerId { get; }
        /// <summary>Niveau du combattant ; -1 s'il est inconnu.</summary>
        public int Level { get; } = -1;
        /// <summary>Cadre du portrait dans le contrôle.</summary>
        public Rectangle Bounds { get; }
        /// <summary>Combattant dont c'est le tour (<c>GTS</c>) : le pointeur est dessiné derrière lui.</summary>
        public bool IsCurrent { get; }
        /// <summary>Combattant annoncé par <c>GTR</c> en attendant son <c>GTS</c>, ou le combattant courant : cadre doré.</summary>
        public bool IsHighlighted { get; }
        /// <summary>Points de vie restants entre 0 et 1 ; 1 quand ils sont inconnus (le serveur ne les a pas encore envoyés).</summary>
        public double LifeRatio => MaximumLife > 0 && Life >= 0 ? Math.Max(0, Math.Min(1, (double)Life / MaximumLife)) : (Life == 0 ? 0 : 1);
    }

    /// <summary>
    /// Ligne de temps du combat (<c>Timeline</c> du client 1.34) : un portrait par combattant vivant dans l'ordre de jeu
    /// (<c>GTL</c>), pointeur orange derrière le combattant dont c'est le tour (<c>GTS</c>), cadre doré sur celui qu'annonce
    /// <c>GTR</c>, barre de vie teintée de la couleur de l'équipe (<c>TEAMS_COLOR</c> : rouge, bleu), chrono vertical du tour
    /// (<c>GTS&lt;id&gt;|&lt;ms&gt;</c>) et portrait pris dans la pose <c>static</c> orientée à droite des sprites exportés, grisé pour
    /// un combattant invisible. Les images du client sont lues hors du fil de l'interface ; sans elles, le contrôle dessine
    /// des cadres de la palette. Les événements de <see cref="Fights"/> arrivent sur le fil réseau : tout passe par <see cref="BotUi.OnUi"/>.
    /// <para>Lot X10, comme <c>Timeline.generate</c> : un invoqué (<see cref="CombatFighter.IsSummoned"/>) est dessiné à 80 %, 2 pixels
    /// plus bas, au pas de 28 pixels, sur le fond <c>TimelineItemSummonedBg</c> qui part du portrait non invoqué précédent (le
    /// serveur range les invoqués après leur invocateur dans <c>GTL</c>) ; le bouton orange <c>_btnOpenClose</c> replie ou déplie
    /// tous les portraits ; le survol éclaircit le fond du portrait (<c>_mcBackRect._alpha = 50</c>) et lève
    /// <see cref="FighterHovered"/> (la carte montre alors les effets du combattant) ; le clic gauche lève
    /// <see cref="FighterClicked"/> (la fenêtre lance le sort visé sur lui, puis ouvre sa fiche <c>PlayerInfos</c>).</para>
    /// </summary>
    public sealed class TimelineControl : Control
    {
        /// <summary><c>ITEM_WIDTH</c> du client : pas entre deux portraits.</summary>
        public const int ItemWidth = 34;
        /// <summary>Taille d'un portrait (symbole <c>TimelineItem</c> à l'échelle 1).</summary>
        public const int ItemHeight = 35, ItemImageWidth = 30;
        /// <summary>Hauteur du pointeur au-dessus du portrait (symbole <c>TimelinePointer</c>, 68 × 104 à l'échelle 2).</summary>
        public const int PointerOverhang = 17;
        /// <summary><c>ITEM_SUMMONED_WIDTH</c> : pas d'un invoqué ; <c>ITEM_SUMMONED_HEIGHT_DELTA</c> : son décalage vers le bas.</summary>
        public const int SummonedItemWidth = 28, SummonedHeightDelta = 2;
        /// <summary>Échelle d'un invoqué (<c>_xscale = _yscale = 80</c>).</summary>
        public const float SummonedScale = 0.8f;
        /// <summary>Hauteur du fond des invocations (symbole <c>TimelineItemSummonedBg</c> : filets en y 0 et 31, corps de 30).</summary>
        public const int SummonedBackgroundHeight = 32;
        /// <summary>Bouton replier / déplier (<c>_btnOpenClose</c> du symbole <c>Timeline</c> : 15 × 40, orange #FF6600).</summary>
        public const int ToggleWidth = 15, ToggleHeight = 40;
        private const int ToggleGap = 3;
        /// <summary>Couleur des filets du fond des invocations (#D5CFAA) et opacité de son corps blanc (40 %).</summary>
        private static readonly Color SummonedRule = Color.FromArgb(213, 207, 170);
        private static readonly Color ToggleColor = Color.FromArgb(255, 102, 0);
        private const int PaddingX = 8, PaddingTop = 4, PaddingBottom = 6;
        private static readonly Color[] TeamColors = { Color.FromArgb(255, 0, 0), Color.FromArgb(0, 0, 255) };

        private readonly Timer chrono = new Timer { Interval = 250 };
        private readonly ToolTip tips = new ToolTip();
        private readonly ActorSprites sprites;
        private Accounts account;
        private Bitmap itemBack, itemLife, pointer;
        private Bitmap lifeBlue;
        private FightTimeline timeline;
        private List<TimelineEntry> entries = new List<TimelineEntry>();
        private List<Rectangle> summonedBackgrounds = new List<Rectangle>();
        private Rectangle toggle;
        private int hovered = -1, hoveredFighter;
        private bool released, collapsed, toggleHovered;

        public TimelineControl() : this(null) { }

        /// <param name="spriteDirectory">Dossier des sprites d'acteurs ; <c>null</c> = <see cref="ActorSprites.DefaultDirectory"/>.</param>
        public TimelineControl(string spriteDirectory)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = BotUi.Frame; ForeColor = BotUi.PaperLight; Font = BotFonts.Get(8); TabStop = false; Visible = false;
            AccessibleRole = AccessibleRole.List; AccessibleName = "Ligne de temps du combat"; Name = "fight-timeline";
            Height = PaddingTop + PointerOverhang + ItemHeight + PaddingBottom;
            sprites = new ActorSprites(spriteDirectory);
            sprites.SheetsLoaded += (s, e) => BotUi.OnUi(this, () => Invalidate());
            chrono.Tick += (s, e) => { if (timeline == null || timeline.CurrentActorId == 0) chrono.Stop(); Invalidate(); };
            BannerArt.Request(this, "TimelineItem_fond", image => { itemBack = image; Invalidate(); });
            BannerArt.Request(this, "TimelineItem_vie", image => { itemLife = image; Invalidate(); });
            BannerArt.Request(this, "TimelinePointer", image => { pointer = image; Invalidate(); });
        }

        /// <summary>Clic gauche sur un portrait : la fenêtre lance le sort visé sur ce combattant puis ouvre sa fiche.</summary>
        public event EventHandler<TimelineEntry> FighterClicked;
        /// <summary>La souris entre sur un portrait, ou les quitte tous (<c>null</c>) : la carte montre ou cache les effets du combattant.</summary>
        public event EventHandler<TimelineEntry> FighterHovered;

        /// <summary>Portraits affichés, dans l'ordre de jeu.</summary>
        public IReadOnlyList<TimelineEntry> Entries => entries;
        /// <summary>Fonds des invocations (<c>TimelineItemSummonedBg</c>) : un par invocateur suivi d'invoqués, du portrait non invoqué au dernier invoqué.</summary>
        public IReadOnlyList<Rectangle> SummonedBackgrounds => summonedBackgrounds;
        /// <summary>Cadre du bouton replier / déplier dans le contrôle.</summary>
        public Rectangle ToggleBounds => toggle;
        /// <summary>Portrait sous la souris, ou <c>null</c>.</summary>
        public TimelineEntry HoveredEntry => hovered >= 0 && hovered < entries.Count ? entries[hovered] : null;
        /// <summary>Portraits repliés par le bouton (<c>opened = false</c> du client : seul le bouton reste visible).</summary>
        public bool Collapsed
        {
            get => collapsed;
            set { if (collapsed == value) return; collapsed = value; SetHovered(null); RefreshFromFight(); }
        }
        /// <summary>Combattant dont c'est le tour (<c>GTS</c>) ; 0 hors tour.</summary>
        public int CurrentFighterId => timeline?.CurrentActorId ?? 0;
        /// <summary>Combattant mis en avant : celui du tour, sinon celui qu'annonce <c>GTR</c>.</summary>
        public int HighlightedFighterId => timeline == null ? 0 : (timeline.CurrentActorId != 0 ? timeline.CurrentActorId : timeline.ReadyActorId);
        /// <summary>Temps restant du tour courant, en millisecondes (0 hors tour).</summary>
        public int RemainingMilliseconds => timeline?.RemainingMilliseconds(DateTime.UtcNow) ?? 0;
        /// <summary>Vrai quand les trois symboles du client (<c>TimelineItem</c>, sa barre de vie, <c>TimelinePointer</c>) sont chargés.</summary>
        public bool HasClientImages => itemBack != null && itemLife != null && pointer != null;

        /// <summary>Associe la ligne de temps à la session (thread de l'interface) ; <c>null</c> la détache.</summary>
        public void Bind(Accounts value)
        {
            Release();
            account = value;
            var fight = account?.Game?.Fight;
            if (fight != null) { fight.CombatChanged += OnCombatChanged; released = false; }
            RefreshFromFight();
        }

        /// <summary>Retire les abonnements (fermeture de la fenêtre) ; tolère une session déjà libérée.</summary>
        public void Release()
        {
            if (released) return;
            released = true;
            var fight = account?.Game?.Fight;
            if (fight != null) fight.CombatChanged -= OnCombatChanged;
            account = null; chrono.Stop();
        }

        private void OnCombatChanged() => BotUi.OnUi(this, RefreshFromFight);

        /// <summary>Recopie l'état du combat (ordre, tour, combattants) et recalcule les portraits (thread de l'interface).</summary>
        public void RefreshFromFight()
        {
            if (IsDisposed || Disposing) return;
            var fight = account?.Game?.Fight;
            if (fight == null || !fight.IsInFight)
            {
                timeline = null; entries = new List<TimelineEntry>(); summonedBackgrounds = new List<Rectangle>(); toggle = Rectangle.Empty;
                SetHovered(null); Visible = false; chrono.Stop(); sprites.ReleaseAll(); return;
            }
            timeline = fight.Timeline;
            IReadOnlyDictionary<int, CombatFighter> fighters = fight.Fighters;
            var list = new List<TimelineEntry>();
            var backgrounds = new List<Rectangle>();
            int x = PaddingX, top = PaddingTop + PointerOverhang, highlighted = HighlightedFighterId;
            Rectangle? lastRegular = null; int group = -1;
            foreach (int id in timeline.Order)
            {
                CombatFighter fighter;
                fighters.TryGetValue(id, out fighter);
                if (fighter != null && fighter.IsDead) continue;
                Rectangle bounds;
                if (fighter == null || !fighter.IsSummoned)
                {
                    bounds = new Rectangle(x + (ItemWidth - ItemImageWidth) / 2, top, ItemImageWidth, ItemHeight);
                    lastRegular = bounds; group = -1;
                    x += ItemWidth;
                }
                else
                {
                    // Timeline.generate : invoqué à 80 %, 2 px plus bas, pas de 28 px ; le fond part du dernier portrait non invoqué
                    // (_x du fond = _x de ce portrait, largeur = écart + largeur de l'invoqué + 1).
                    bounds = new Rectangle(x + (ItemWidth - ItemImageWidth) / 2, top + SummonedHeightDelta,
                        (int)Math.Round(ItemImageWidth * SummonedScale), (int)Math.Round(ItemHeight * SummonedScale));
                    if (lastRegular.HasValue)
                    {
                        var background = new Rectangle(lastRegular.Value.X, top, bounds.Right + 1 - lastRegular.Value.X, SummonedBackgroundHeight);
                        if (group >= 0) backgrounds[group] = background; else { group = backgrounds.Count; backgrounds.Add(background); }
                    }
                    x += SummonedItemWidth;
                }
                list.Add(new TimelineEntry(id, fighter, bounds, id == timeline.CurrentActorId, id == highlighted));
            }
            entries = list; summonedBackgrounds = backgrounds;
            // Bouton replier / déplier à droite des portraits ; replié, il reste seul (layout_mc._visible = false).
            int toggleLeft = collapsed ? PaddingX : x + ToggleGap;
            toggle = new Rectangle(toggleLeft, top + (ItemHeight - ToggleHeight) / 2, ToggleWidth, ToggleHeight);
            Width = toggle.Right + PaddingX;
            Visible = list.Count > 0;
            if (hovered >= list.Count || (hovered >= 0 && list[hovered].FighterId != hoveredFighter)) SetHovered(null);
            if (!collapsed && timeline.CurrentActorId != 0 && timeline.TurnDurationMilliseconds > 0) chrono.Start(); else chrono.Stop();
            AccessibleName = "Ligne de temps du combat : " + string.Join(", ", list.Select(entry => entry.Name));
            Center();
            Invalidate();
        }

        /// <summary>Place le contrôle en haut de son parent, centré (appelé au redimensionnement de la carte).</summary>
        public void Center()
        {
            if (Parent == null) return;
            Location = new Point(Math.Max(0, (Parent.ClientSize.Width - Width) / 2), 6);
        }

        /// <summary>Portrait sous le point donné (repère du contrôle), ou <c>null</c>.</summary>
        public TimelineEntry EntryAt(Point point) => collapsed ? null : entries.FirstOrDefault(entry => Rectangle.Inflate(entry.Bounds, 2, entry.IsSummoned ? 1 : 2).Contains(point));

        /// <summary>Simule le clic gauche sur le portrait d'un combattant (tests, raccourci) ; faux s'il n'est pas affiché.</summary>
        public bool ClickFighter(int fighterId)
        {
            TimelineEntry entry = collapsed ? null : entries.FirstOrDefault(candidate => candidate.FighterId == fighterId);
            if (entry == null) return false;
            FighterClicked?.Invoke(this, entry);
            return true;
        }

        private void SetHovered(TimelineEntry entry)
        {
            int index = entry == null ? -1 : entries.IndexOf(entry);
            int id = index < 0 ? 0 : entry.FighterId;
            if (index == hovered && id == hoveredFighter) return;
            bool changed = id != hoveredFighter;
            hovered = index; hoveredFighter = id;
            tips.SetToolTip(this, index < 0 ? string.Empty : Describe(entry));
            Invalidate();
            if (changed) FighterHovered?.Invoke(this, index < 0 ? null : entry);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            using (var rule = new Pen(BotUi.Gold)) graphics.DrawRectangle(rule, 0, 0, Width - 1, Height - 1);
            if (entries.Count == 0) return;
            DrawToggle(graphics);
            if (collapsed) return;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            DrawSummonedBackgrounds(graphics);
            int remaining = RemainingMilliseconds, duration = timeline?.TurnDurationMilliseconds ?? 0;
            for (int index = 0; index < entries.Count; index++)
            {
                TimelineEntry entry = entries[index];
                Rectangle item = entry.Bounds;
                // Le pointeur, le portrait et le chrono d'un invoqué suivent son échelle (pointer_mc._xscale = item._xscale).
                float scale = entry.IsSummoned ? SummonedScale : 1f;
                int overhang = (int)Math.Round(PointerOverhang * scale), margin = (int)Math.Round(2 * scale);
                if (entry.IsCurrent)
                {
                    var pointerBounds = new Rectangle(item.X - margin, item.Y - overhang, item.Width + 2 * margin, item.Height + overhang);
                    if (pointer != null) BannerArt.Draw(graphics, pointer, pointerBounds);
                    else using (var brush = new SolidBrush(ToggleColor)) graphics.FillRectangle(brush, pointerBounds);
                }
                // Survol : _mcBackRect._alpha = 50, le fond blanc du portrait laisse voir la barre.
                if (itemBack != null) BannerArt.Draw(graphics, itemBack, item, false, index == hovered ? 0.5f : 1f);
                else
                {
                    using (var paper = new SolidBrush(index == hovered ? Color.FromArgb(128, BotUi.PaperLight) : BotUi.PaperLight)) graphics.FillRectangle(paper, item);
                    using (var edge = new Pen(BotUi.Frame)) graphics.DrawRectangle(edge, item);
                }
                DrawPortrait(graphics, entry, new Rectangle(item.X + margin, item.Y + margin, item.Width - 4 * margin, item.Height - 2 * margin));
                DrawLife(graphics, entry, item);
                if (entry.IsCurrent && duration > 0)
                {
                    // Chrono du client (_mcChrono) : rectangle vertical qui se vide avec le temps du tour, à gauche du portrait.
                    int height = (int)Math.Round((item.Height - 4) * Math.Max(0, Math.Min(1, (double)remaining / duration)));
                    using (var brush = new SolidBrush(Color.FromArgb(220, 255, 102, 0)))
                        graphics.FillRectangle(brush, item.X + 1, item.Bottom - 2 - height, 3, height);
                }
                if (entry.IsHighlighted) using (var gold = new Pen(BotUi.Gold, 2)) graphics.DrawRectangle(gold, Rectangle.Inflate(item, 1, 1));
            }
        }

        /// <summary>
        /// Fond des invocations, aux mesures du symbole <c>TimelineItemSummonedBg</c> : corps blanc à 40 % entre deux filets
        /// #D5CFAA d'un pixel (y 0 et 31), fermé à droite par un filet vertical (<c>_mcEnd</c> posé à la largeur du corps).
        /// </summary>
        private void DrawSummonedBackgrounds(Graphics graphics)
        {
            if (summonedBackgrounds.Count == 0) return;
            GraphicsState state = graphics.Save();
            try
            {
                graphics.SmoothingMode = SmoothingMode.None; graphics.PixelOffsetMode = PixelOffsetMode.Default;
                using (var body = new SolidBrush(Color.FromArgb(102, 255, 255, 255)))
                using (var rule = new SolidBrush(SummonedRule))
                    foreach (Rectangle area in summonedBackgrounds)
                    {
                        int width = area.Width - 1;
                        graphics.FillRectangle(body, area.X, area.Y + 1, width, area.Height - 2);
                        graphics.FillRectangle(rule, area.X, area.Y, width, 1);
                        graphics.FillRectangle(rule, area.X, area.Bottom - 1, width, 1);
                        graphics.FillRectangle(rule, area.X + width, area.Y + 1, 1, area.Height - 2);
                    }
            }
            finally { graphics.Restore(state); }
        }

        /// <summary>Bouton <c>_btnOpenClose</c> : rectangle orange et double flèche blanche (deux triangles autour du centre).</summary>
        private void DrawToggle(Graphics graphics)
        {
            if (toggle.IsEmpty) return;
            GraphicsState state = graphics.Save();
            try
            {
                graphics.SmoothingMode = SmoothingMode.None;
                using (var fill = new SolidBrush(toggleHovered ? Color.FromArgb(255, 136, 51) : ToggleColor)) graphics.FillRectangle(fill, toggle);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                // Tracé du symbole : triangles (-1, 6) (-6, 0) (-1, -6) et (6, 0) (1, 6) (1, -6) autour de (8, 18) du bouton.
                float centerX = toggle.X + 8, centerY = toggle.Y + 18;
                using (var white = new SolidBrush(Color.White))
                {
                    graphics.FillPolygon(white, new[] { new PointF(centerX - 1, centerY + 6), new PointF(centerX - 6, centerY), new PointF(centerX - 1, centerY - 6) });
                    graphics.FillPolygon(white, new[] { new PointF(centerX + 6, centerY), new PointF(centerX + 1, centerY + 6), new PointF(centerX + 1, centerY - 6) });
                }
            }
            finally { graphics.Restore(state); }
        }

        private void DrawPortrait(Graphics graphics, TimelineEntry entry, Rectangle area)
        {
            SpritePose pose = entry.Gfx > 0 ? sprites.Resolve(entry.Gfx, 1, false, "static") : null;
            SpriteSheet sheet = pose?.Sheet;
            if (sheet == null)
            {
                // Silhouette de la palette : initiale du nom, grisée pour un combattant invisible.
                using (var brush = new SolidBrush(entry.IsInvisible ? BotUi.Muted : BotUi.Ink))
                using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    graphics.DrawString(entry.Name.Length > 0 ? entry.Name.Substring(0, 1).ToUpperInvariant() : "?", BotFonts.Get(10, FontStyle.Bold), brush, area, format);
                return;
            }
            Rectangle source = sheet.Source(0);
            // Le client montre le sprite « staticR » à 80 % : ici il est ajusté au cadre blanc du portrait, proportions gardées.
            float scale = Math.Min((float)area.Width / source.Width, (float)area.Height / source.Height);
            var target = new RectangleF(area.X + (area.Width - source.Width * scale) / 2, area.Bottom - source.Height * scale, source.Width * scale, source.Height * scale);
            GraphicsState state = graphics.Save();
            try
            {
                graphics.SetClip(area);
                lock (sheet.Image)
                {
                    if (!entry.IsInvisible) graphics.DrawImage(sheet.Image, target, source, GraphicsUnit.Pixel);
                    else using (var attributes = new ImageAttributes())
                    {
                        attributes.SetColorMatrix(new ColorMatrix(new[] {
                            new[] { 0.30f, 0.30f, 0.30f, 0, 0 }, new[] { 0.59f, 0.59f, 0.59f, 0, 0 }, new[] { 0.11f, 0.11f, 0.11f, 0, 0 },
                            new[] { 0, 0, 0, 0.45f, 0f }, new[] { 0, 0, 0, 0, 1f } }));
                        var points = new[] { target.Location, new PointF(target.Right, target.Top), new PointF(target.Left, target.Bottom) };
                        graphics.DrawImage(sheet.Image, points, source, GraphicsUnit.Pixel, attributes);
                    }
                }
            }
            finally { graphics.Restore(state); }
        }

        private void DrawLife(Graphics graphics, TimelineEntry entry, Rectangle item)
        {
            double ratio = entry.LifeRatio;
            if (ratio <= 0) return;
            int team = entry.Team == 1 ? 1 : 0;
            Bitmap bar = team == 0 ? itemLife : BlueLife();
            // _mcHealth._yscale = pv / pvMax : la barre se remplit depuis le bas, teintée de TEAMS_COLOR[équipe].
            var clip = new Rectangle(item.X, item.Y + (int)Math.Round(item.Height * (1 - ratio)), item.Width, item.Height);
            GraphicsState state = graphics.Save();
            try
            {
                graphics.SetClip(clip);
                if (bar != null) BannerArt.Draw(graphics, bar, item);
                else using (var brush = new SolidBrush(TeamColors[team])) graphics.FillRectangle(brush, new Rectangle(item.Right - 6, item.Y + 3, 4, item.Height - 4));
            }
            finally { graphics.Restore(state); }
        }

        private Bitmap BlueLife()
        {
            if (lifeBlue != null || itemLife == null) return lifeBlue;
            try { lifeBlue = ClientAssets.Tinted(itemLife, 0x0000FF); }
            catch (Exception error) when (!(error is OutOfMemoryException)) { lifeBlue = null; }
            return lifeBlue;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool overToggle = toggle.Contains(e.Location);
            if (overToggle != toggleHovered) { toggleHovered = overToggle; Invalidate(toggle); }
            Cursor = overToggle || EntryAt(e.Location) != null ? Cursors.Hand : Cursors.Default;
            SetHovered(overToggle ? null : EntryAt(e.Location));
            if (overToggle) tips.SetToolTip(this, collapsed ? "Afficher la ligne de temps" : "Cacher la ligne de temps");
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (toggleHovered) { toggleHovered = false; Invalidate(toggle); }
            SetHovered(null); tips.SetToolTip(this, string.Empty);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            if (toggle.Contains(e.Location)) { Collapsed = !collapsed; return; }
            TimelineEntry entry = EntryAt(e.Location);
            if (entry != null) FighterClicked?.Invoke(this, entry);
        }

        /// <summary>Infobulle d'un portrait : nom, points de vie, PA / PM, temps restant du tour, invisibilité.</summary>
        public string Describe(TimelineEntry entry)
        {
            if (entry == null) return string.Empty;
            var text = new System.Text.StringBuilder(entry.Name);
            if (entry.Life >= 0) text.Append(" · ").Append(entry.Life.ToString(CultureInfo.InvariantCulture)).Append(entry.MaximumLife > 0 ? " / " + entry.MaximumLife.ToString(CultureInfo.InvariantCulture) : string.Empty).Append(" PV");
            if (entry.ActionPoints >= 0) text.Append(" · ").Append(entry.ActionPoints.ToString(CultureInfo.InvariantCulture)).Append(" PA");
            if (entry.MovementPoints >= 0) text.Append(" · ").Append(entry.MovementPoints.ToString(CultureInfo.InvariantCulture)).Append(" PM");
            if (entry.IsCurrent) text.Append(" · tour en cours, ").Append(((RemainingMilliseconds + 999) / 1000).ToString(CultureInfo.InvariantCulture)).Append(" s");
            if (entry.IsInvisible) text.Append(" · invisible");
            if (entry.IsSummoned) text.Append(" · ").Append(BannerArt.Text("SUMMONED_CREATURE", "Créature invoquée"));
            return text.ToString();
        }

        // La ligne de temps ne traite que le survol et le clic gauche ; le clic droit et la molette n'y font rien.
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Release();
                chrono.Dispose(); tips.Dispose(); sprites.Dispose();
                lifeBlue?.Dispose(); lifeBlue = null;
            }
            base.Dispose(disposing);
        }
    }
}
