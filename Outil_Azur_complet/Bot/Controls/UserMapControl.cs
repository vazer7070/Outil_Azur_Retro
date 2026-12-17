using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Tool_BotProtocol.Game.Accounts;
using Tool_BotProtocol.Game.Maps;
using Tool_BotProtocol.Game.Maps.Mouvements;
using Map = Tool_BotProtocol.Game.Maps.Map;

namespace Outil_Azur_complet.Bot.Controls
{
    /// <summary>
    /// Vue de la carte du bot : décor (<see cref="BotMapArtwork"/>), cellules, acteurs animés (partie
    /// <c>UserMapControl.Actors.cs</c>), zoom et déplacement de la vue. Un clic sur le sprite d'un acteur lève
    /// <see cref="ActorClicked"/>, ailleurs <see cref="CellClicked"/> ; le survol d'un acteur affiche sa surtête.
    /// </summary>
    [Serializable]
    public partial class UserMapControl : UserControl
    {
        public int H { get; set; }
        public int W { get; set; }
        private bool MouseIn;
        private UserMapCell CellH;
        private UserMapCell CellBottom;
        private Accounts Account;
        public MapQuality MQ;
        private ConcurrentDictionary<int, Animations> Anim;
        private System.Windows.Forms.Timer AnimTimer;
        private Func<double> animationClock;
        private readonly Func<double> defaultClock;
        // Lot AN1 : séquenceur visuel, animations ponctuelles et fantômes, effets ; tous menés par la minuterie de 33 ms.
        private readonly ActorAnimationQueue animationQueue = new ActorAnimationQueue();
        private readonly FightVisualSequencer sequencer = new FightVisualSequencer();
        private readonly MapEffectSet effects = new MapEffectSet();
        private readonly MapView effectView;
        /// <summary>États des acteurs du dernier dessin (ancres des effets), ou <c>null</c>.</summary>
        private ActorVisualState[] frameStates;
        private bool ShowAnim;
        private bool ShowCell;
        private readonly ToolTip hoverTip = new ToolTip();
        private string hoverTipText;
        private BotMapArtwork artwork;
        private string renderedMapData;
        private int renderedMapId = -1;
        private int renderedWidth, renderedHeight, renderedBackground;
        private string artworkError;
        private PointF[][] worldPolygons;
        private RectangleF worldBounds;
        private float fitScale = 1, viewScale = 1;
        private double zoom = 1;
        private PointF pan, origin;
        private Point dragStart;
        private PointF dragPan;
        private bool panning, movedDuringClick;
        private bool showGrid;
        private HashSet<short> spellTargets;
        public Func<short, string> SpellTargetReason { get; set; }
        /// <summary>
        /// Cibles valides du sort armé (null : visée terminée). Comme le client, la flèche reste et le curseur du sort est posé
        /// à côté (lot X8, <c>UserMapControl.Aim.cs</c>), avec la croix d'interdiction hors de ces cellules.
        /// </summary>
        public void SetSpellTargets(IEnumerable<short> validCells)
        {
            spellTargets = validCells == null ? null : new HashSet<short>(validCells);
            Cursor = BaseCursor;
            UpdatePointer();
            InvalidateCursor();
            Invalidate();
        }
        private Cursor BaseCursor => Cursors.Default;
        public event Action DisplayStateChanged;
        public int ZoomPercent => (int)Math.Round(zoom * 100);
        public int MissingAssetCount => (artwork?.MissingAssetCount ?? 0) + missingSprites.Count;
        public string ArtworkStatus => (artwork?.Status ?? artworkError ?? Account?.Game?.Map?.LoadError ?? "En attente de la carte")
            + (missingSprites.Count == 0 ? "" : " · " + missingSprites.Count + " sprite(s) absent(s), repères affichés : "
                + string.Join(" · ", missingSprites.Values.Where(reason => !string.IsNullOrEmpty(reason)).Distinct().Take(2)));
        public bool ShowGrid { get => showGrid; set { showGrid = value; Invalidate(); DisplayStateChanged?.Invoke(); } }

        [Browsable(false)]
        public int RealCellHeight { get; private set; }
        [Browsable(false)]
        public int RealcellWidth { get; private set; }
        public Color CellInactive { get; set; }
        public Color CellActive { get; set; }
        public bool TraceOnOver { get; set; }

        [Browsable(false)]
        public UserMapCell CurrentCellHover { get; set; }
        public Color BorderColorOver { get; set; }

        [Browsable(false)]
        public UserMapCell[] Cells { get; set; }
        public void SetAccount(Accounts A) { Account = A; HookFight(); }
        public bool ShowAnimations
        {
            get => ShowAnim;
            set
            {
                ShowAnim = value;
                if (!ShowAnim) StopAnimations();
            }
        }
        public bool ShowCellId
        {
            get => ShowCell;
            set
            {
                ShowCell = value;
                Invalidate();
                DisplayStateChanged?.Invoke();
            }
        }
        public MapQuality MapQ
        {
            get => MQ;
            set
            {
                MQ = value;
                Invalidate();
            }
        }
        public delegate void CellClickedHandler(UserMapCell cell, MouseButtons Buttons, bool Goodies);
        public event CellClickedHandler CellClicked;
        /// <summary>La souris passe sur une autre cellule (null : elle quitte la carte). Sert à l'aperçu du chemin.</summary>
        public event Action<UserMapCell> CellHovered;

        public UserMapControl() : this(null, null) { }
        /// <param name="movementClock">Horloge (ms) des déplacements et des bulles ; injectée par les tests.</param>
        /// <param name="actorSpriteDirectory">Dossier des sprites (par défaut <c>ressources/Bot/sprites</c>).</param>
        /// <param name="overheadDirectory">Dossier des smileys, émotes et étoiles (par défaut <c>ressources/Bot</c>).</param>
        public UserMapControl(Func<double> movementClock, string actorSpriteDirectory = null, string overheadDirectory = null)
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            defaultClock = () => elapsed.Elapsed.TotalMilliseconds;
            animationClock = movementClock ?? defaultClock;
            sprites = new ActorSprites(actorSpriteDirectory);
            sprites.SheetsLoaded += AssetsArrived;
            overheadImages = new OverheadImages(overheadDirectory);
            overheadImages.Loaded += AssetsArrived;
            // L'horloge peut être remplacée ensuite (Clock) : les bulles la relisent à chaque appel.
            bubbles = new BubbleLayer(() => animationClock());
            effectView = new MapView(this);
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            InitializeComponent();
            MQ = MapQuality.HAUT;
            H = 17;
            W = 15;
            TraceOnOver = false;
            CellInactive = Color.DarkGray;
            CellActive = Color.Azure;
            ShowAnim = true;
            BackColor = Color.FromArgb(211, 204, 169);
            TabStop = true;
            Anim = new ConcurrentDictionary<int, Animations>();
            AnimTimer = new System.Windows.Forms.Timer { Interval = 33 };
            AnimTimer.Tick += OnAnimationTick;
            SetCellNum();
            DrawGrille();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (AnimTimer != null)
                {
                    AnimTimer.Stop();
                    AnimTimer.Dispose();
                }
                StopAnimations();
                ClearVisuals();
                hoverTip.Dispose();
                artwork?.Dispose();
                DisposeAimLayers();
                UnhookFight();
                // Après le dernier Paint, sur le fil de l'interface : les images ne sont plus dessinées.
                sprites.SheetsLoaded -= AssetsArrived;
                sprites.Dispose();
                overheadImages.Loaded -= AssetsArrived;
                overheadImages.Dispose();
                bubbles.Clear();
                components?.Dispose();
            }
            base.Dispose(disposing);
        }

        public void SetCellNum()
        {
            int count = Account != null ? Account.Game?.Map?.MapCells?.Length ?? 0 : H * (2 * W - 1) - (W - 1);
            Cells = new UserMapCell[Math.Max(0, count)];
            for (int id = 0; id < Cells.Length; id++) Cells[id] = new UserMapCell((short)id);
            LoadArtwork();
        }

        public void DrawGrille()
        {
            if (Cells == null || Cells.Length == 0 || W < 2 || Width < 1 || Height < 1) return;
            int period = 2 * W - 1;
            int last = Cells.Length - 1;
            int rows = 2 * (last / period) + (last % period >= W ? 1 : 0) + 1;
            worldPolygons = new PointF[Cells.Length][];
            worldBounds = artwork != null && artwork.Cells.Length == Cells.Length
                ? artwork.WorldBounds : new RectangleF(0, 0, W * BotMapArtwork.CellWidth, (rows + 1) * BotMapArtwork.CellHeight / 2);
            foreach (UserMapCell cell in Cells)
            {
                int within = cell.id % period;
                int row = 2 * (cell.id / period) + (within >= W ? 1 : 0);
                int column = within >= W ? within - W : within;
                var center = new PointF((column + (row % 2 == 0 ? .5f : 1f)) * BotMapArtwork.CellWidth,
                    (row + 1) * BotMapArtwork.CellHeight / 2);
                worldPolygons[cell.id] = artwork != null && artwork.Cells.Length == Cells.Length
                    ? artwork.Cells[cell.id].Polygon : BotMapArtwork.Diamond(center);
            }
            UpdateViewport();
            Invalidate();
        }

        private void LoadArtwork()
        {
            Map map = Account?.Game?.Map;
            if (map != null && renderedMapId == map.MapID && renderedMapData == map.MapData
                && renderedWidth == map.MapWidth && renderedHeight == map.MapHeight && renderedBackground == map.Back_ID) return;
            artwork?.Dispose(); artwork = null;
            StopAnimations();
            // Nouvelle carte : les sprites retournent à la bibliothèque partagée, bulles et survol sont oubliés.
            ClearVisuals();
            frameStates = null;
            sprites.ReleaseAll();
            missingSprites.Clear(); bubbles.Clear(); staleEntryEmotes.Clear();
            hoveredKey = null; pathPreview = null; pathSelection = false; pointerSets = null;
            DisposeAimLayers();
            renderedMapId = map?.MapID ?? -1; renderedMapData = map?.MapData;
            renderedWidth = map?.MapWidth ?? 0; renderedHeight = map?.MapHeight ?? 0; renderedBackground = map?.Back_ID ?? 0;
            artworkError = null;
            if (map?.HasMapData == true)
            {
                try
                {
                    // Les PNG sont lus par une tâche de fond : la vue se recadre et se redessine quand ils arrivent.
                    artwork = new BotMapArtwork(map);
                    artwork.AssetsLoaded += ArtworkAssetsLoaded;
                    artwork.CellChanged += ArtworkCellChanged;
                    if (artwork.AssetsReady) ArtworkAssetsLoaded(artwork, EventArgs.Empty);
                }
                catch (Exception error)
                {
                    artworkError = "Décor indisponible : " + error.Message;
                    Account.Logger.LogError("CARTE", artworkError);
                }
            }
            zoom = 1; pan = PointF.Empty; CellH = null;
            DisplayStateChanged?.Invoke();
        }

        /// <summary>
        /// <c>GDC</c> (lot X7) : redécode la cellule dans le décor d'après ses dix caractères effectifs (<see cref="Map.CellDataOf"/>)
        /// et redessine la vue (ligne de vue et déplacement changent la couleur de repli). Fil de l'interface. Vrai si l'image
        /// de la cellule change (ses PNG arrivent ensuite par <see cref="BotMapArtwork.CellChanged"/>).
        /// </summary>
        public bool RefreshCell(int cellId)
        {
            Map map = Account?.Game?.Map;
            string data = map?.CellDataOf(cellId);
            bool changed = artwork != null && data != null && artwork.UpdateCell(cellId, data);
            Invalidate();
            return changed;
        }

        private void ArtworkCellChanged(int cellId)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { if (IsHandleCreated) BeginInvoke(new Action(() => ArtworkCellChanged(cellId))); }
                catch (InvalidOperationException) { }
                return;
            }
            // Le niveau ou l'activité de la cellule déplacent son losange : la grille cliquable suit le décor.
            DrawGrille();
        }

        private void ArtworkAssetsLoaded(object sender, EventArgs e)
        {
            if (IsDisposed || !ReferenceEquals(sender, artwork)) return;
            if (InvokeRequired)
            {
                try { if (IsHandleCreated) BeginInvoke(new Action(() => ArtworkAssetsLoaded(sender, e))); }
                catch (InvalidOperationException) { } // poignée détruite entre-temps : plus rien à redessiner
                return;
            }
            DrawGrille();
            DisplayStateChanged?.Invoke();
        }

        private void UpdateViewport()
        {
            if (worldPolygons == null || worldBounds.Width <= 0 || worldBounds.Height <= 0) return;
            fitScale = Math.Max(.01f, Math.Min((Width - 16f) / worldBounds.Width, (Height - 16f) / worldBounds.Height));
            viewScale = fitScale * (float)zoom;
            origin = new PointF((Width - worldBounds.Width * viewScale) / 2 - worldBounds.Left * viewScale + pan.X,
                (Height - worldBounds.Height * viewScale) / 2 - worldBounds.Top * viewScale + pan.Y);
            foreach (UserMapCell cell in Cells)
                cell.Points = worldPolygons[cell.id].Select(point => new Point(
                    (int)Math.Round(point.X * viewScale + origin.X), (int)Math.Round(point.Y * viewScale + origin.Y))).ToArray();
            RealCellHeight = Math.Max(1, (int)Math.Round(BotMapArtwork.CellHeight * viewScale));
            RealcellWidth = Math.Max(1, (int)Math.Round(BotMapArtwork.CellWidth * viewScale));
        }

        public void ZoomIn() => ZoomAt(zoom * 1.2, new Point(Width / 2, Height / 2));
        public void ZoomOut() => ZoomAt(zoom / 1.2, new Point(Width / 2, Height / 2));
        public void Fit()
        {
            zoom = 1; pan = PointF.Empty; UpdateViewport(); Invalidate(); DisplayStateChanged?.Invoke();
        }

        public void ZoomAt(double factor, Point anchor)
        {
            if (worldPolygons == null || viewScale <= 0) return;
            factor = Math.Max(.5, Math.Min(6, factor));
            PointF worldAnchor = new PointF((anchor.X - origin.X) / viewScale, (anchor.Y - origin.Y) / viewScale);
            zoom = factor; pan = PointF.Empty; UpdateViewport();
            pan = new PointF(anchor.X - (worldAnchor.X * viewScale + origin.X), anchor.Y - (worldAnchor.Y * viewScale + origin.Y));
            UpdateViewport(); Invalidate(); DisplayStateChanged?.Invoke();
        }

        public void PanBy(Point offset)
        {
            pan = new PointF(pan.X + offset.X, pan.Y + offset.Y);
            UpdateViewport(); Invalidate(); DisplayStateChanged?.Invoke();
        }

        private void StopAnimations()
        {
            if (Anim == null) return;
            foreach (Animations animation in Anim.Values) animation.Dispose();
            Anim.Clear();
        }

        private void StartTimer()
        {
            if (AnimTimer != null && !AnimTimer.Enabled && !IsDisposed) AnimTimer.Start();
        }

        /// <summary>
        /// Minuterie de 33 ms, seule de la vue : redessine pendant les déplacements, retire les bulles expirées, fait avancer
        /// le séquenceur visuel, les effets et les animations ponctuelles (<see cref="TickAnimations"/>), s'arrête sinon.
        /// </summary>
        private void OnAnimationTick(object sender, EventArgs e)
        {
            bool expired = bubbles.Prune();
            bool busy = TickAnimations();
            if (Anim.Count > 0 || expired || busy) RequestFrame();
            if (Anim.Count == 0 && !bubbles.HasTimedItems && !busy) AnimTimer.Stop();
        }

        private static readonly bool MonoRuntime = Type.GetType("Mono.Runtime") != null;
        private const int WmNcPaint = 0x0085;

        /// <summary>
        /// Image suivante demandée par la minuterie. Sous Mono (compilation et tests Linux), une fenêtre dont l'exposition
        /// de la zone non cliente attend reste en tête de la file de dessin tant qu'elle est invalidée de nouveau avant
        /// son tour : dès que le dessin de la carte dure plus que la minuterie, la carte animée garde la tête, son
        /// exposition non cliente n'est jamais servie et aucune autre fenêtre du fil n'est plus dessinée (les autres
        /// comptes ouverts, les panneaux autour de la carte). La vue n'a pas de zone non cliente : cette exposition est
        /// acquittée ici, et la demande reprend sa place en fin de file. Windows n'est pas concerné.
        /// </summary>
        private void RequestFrame()
        {
            if (MonoRuntime && IsHandleCreated)
            {
                Message acknowledge = Message.Create(Handle, WmNcPaint, (IntPtr)1, IntPtr.Zero);
                DefWndProc(ref acknowledge);
            }
            Invalidate();
        }

        // ---------------------------------------------------------------- animations du lot AN1

        /// <summary>
        /// Horloge (ms) des déplacements, bulles, animations et effets : celle du constructeur, remplaçable avant usage
        /// (tests, <c>MapControl</c>) ; <c>null</c> rend l'horloge interne.
        /// </summary>
        [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Func<double> Clock
        {
            get => animationClock;
            set { animationClock = value ?? defaultClock; Invalidate(); }
        }

        /// <summary>Animations ponctuelles et fantômes des acteurs.</summary>
        [Browsable(false)]
        public ActorAnimationQueue AnimationQueue => animationQueue;
        /// <summary>Séquenceur visuel (une file par séquenceur du client).</summary>
        [Browsable(false)]
        public FightVisualSequencer Sequencer => sequencer;
        /// <summary>Effets dessinés sur la carte (couches Ground, Depth, Screen).</summary>
        [Browsable(false)]
        public MapEffectSet Effects => effects;
        /// <summary>Accès des effets à la vue (horloge, repères, sprites, ancres des acteurs).</summary>
        [Browsable(false)]
        public MapView EffectView => effectView;
        internal float ViewScale => viewScale;
        /// <summary>Échelle des surtêtes à l'échelle courante de la carte (<see cref="OverheadLayer.ScaleFor"/>) : 1 jusqu'à 100 %, celle de la carte au-delà.</summary>
        public float OverheadScale => OverheadLayer.ScaleFor(viewScale);
        internal PointF ViewOrigin => origin;
        internal ActorSprites Sprites => sprites;

        /// <summary>
        /// Un tick d'animation : <see cref="FightVisualSequencer.Pump"/>, <see cref="MapEffectSet.Update"/> et
        /// <see cref="ActorAnimationQueue.Purge"/> à l'heure de l'horloge ; vrai si l'un d'eux travaille encore (la minuterie
        /// reste active). Appelé par la minuterie, et par les tests avec une horloge injectée.
        /// </summary>
        public bool TickAnimations()
        {
            double now = animationClock();
            bool busy = sequencer.Pump(now);
            busy |= effects.Update(now, effectView);
            busy |= animationQueue.Purge(now);
            return busy;
        }

        /// <summary>Relance la minuterie commune (travail ajouté) et redessine.</summary>
        public void WakeAnimations()
        {
            if (IsDisposed) return;
            StartTimer();
            Invalidate();
        }

        /// <summary>Ajoute une étape à la file <paramref name="queueId"/> et la lance aussitôt si la file était libre.</summary>
        public void EnqueueVisual(long queueId, VisualStep step)
        {
            if (step == null || IsDisposed) return;
            sequencer.Enqueue(queueId, step);
            sequencer.Pump(animationClock());
            WakeAnimations();
        }

        /// <summary>Ajoute un effet à la carte (libéré à sa fin, au changement de carte ou à la fermeture).</summary>
        public void AddEffect(IMapEffect effect)
        {
            if (effect == null) return;
            if (IsDisposed) { (effect as IDisposable)?.Dispose(); return; }
            effects.Add(effect);
            WakeAnimations();
        }

        /// <summary>
        /// Joue une animation ponctuelle sur un acteur dessiné (<see cref="ActorAnimationQueue.Play"/>) : faux si l'acteur
        /// n'est pas sur la carte ou si son gfx n'a pas cette bande (rien n'est inventé à la place). La lecture de la bande
        /// est lancée si besoin ; sa première image est l'heure où elle est prête.
        /// </summary>
        public bool PlayActorAnimation(long actorId, string animation, ActorAnimationMode mode, double? durationMs = null)
        {
            if (string.IsNullOrEmpty(animation) || IsDisposed) return false;
            ActorVisualState state = MainState(actorId);
            if (state == null || !state.IsVisible) return false;
            SpritePose pose = sprites.Resolve(state.GFX, state.Orientation, state.NoFlip, animation);
            if (pose.State == SpriteLoadState.Missing) return false;
            animationQueue.Play(actorId, animation, animationClock(), mode, durationMs, pose.State == SpriteLoadState.Ready ? pose.Sheet : null);
            WakeAnimations();
            return true;
        }

        /// <summary>Fantôme d'un acteur sorti du modèle (mort), dessiné jusqu'à <paramref name="until"/> (heure de l'horloge).</summary>
        public void AddGhost(Tool_BotProtocol.Game.Combats.ActorSnapshot snapshot, string animation, double until)
        {
            if (snapshot == null || IsDisposed) return;
            sprites.Prefetch(snapshot.Gfx, snapshot.Direction, string.IsNullOrEmpty(animation) ? "static" : animation);
            animationQueue.AddGhost(snapshot, animation, animationClock(), until);
            WakeAnimations();
        }

        /// <summary>Oublie étapes, effets, animations ponctuelles et fantômes (changement de carte, carte cachée, fermeture).</summary>
        public void ClearVisuals()
        {
            sequencer.Clear();
            effects.Clear();
            animationQueue.Clear();
        }

        internal bool TryGetCellCenter(int cellId, out PointF world)
        {
            world = PointF.Empty;
            if (worldPolygons == null || cellId < 0 || cellId >= worldPolygons.Length) return false;
            world = WorldCenter(cellId);
            return true;
        }

        /// <summary>
        /// Ancre de l'acteur (ou de son fantôme) tel qu'il a été dessiné au dernier passage : pied, cadre, profondeur et
        /// nom complet de l'animation affichée. Faux s'il n'est pas sur la carte.
        /// </summary>
        public bool TryGetActorAnchor(long actorId, out ActorAnchor anchor)
        {
            anchor = default(ActorAnchor);
            ActorVisualState[] states = frameStates ?? GetActorVisualStates();
            ActorVisualState found = null;
            foreach (ActorVisualState state in states)
            {
                if (state.ActorId != actorId || state.MemberIndex >= 0 || state.Entity is Tool_BotProtocol.Game.Maps.Entities.FightSwordsActor) continue;
                if (found == null || (found.IsGhost && !state.IsGhost)) found = state;
            }
            if (found == null) return false;
            anchor = new ActorAnchor
            {
                ActorId = actorId, CellId = found.CellId, WorldFoot = found.WorldPosition, WorldBounds = found.WorldBounds, Depth = found.Depth,
                BaseAnimation = found.Animation, Animation = found.AnimationName, Kind = found.Kind, ScaleX = found.ScaleX, ScaleY = found.ScaleY,
                IsMirrored = found.IsMirrored, IsVisible = found.IsVisible, IsMoving = found.IsMoving, IsGhost = found.IsGhost, HasSprite = found.HasSprite
            };
            return true;
        }

        protected void OnCellclicked(UserMapCell cell, MouseButtons buttons, bool G) => CellClicked?.Invoke(cell, buttons, G);

        private void ApplyQuality(Graphics g)
        {
            switch (MQ)
            {
                case MapQuality.BAS:
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.CompositingQuality = CompositingQuality.HighSpeed;
                    g.InterpolationMode = InterpolationMode.Low;
                    g.SmoothingMode = SmoothingMode.HighSpeed;
                    break;
                case MapQuality.MOYEN:
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.CompositingQuality = CompositingQuality.GammaCorrected;
                    g.InterpolationMode = InterpolationMode.High;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    break;
                case MapQuality.HAUT:
                    g.CompositingMode = CompositingMode.SourceOver;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    break;
            }
        }

        /// <summary>Dessine toute la vue (décor, cellules, acteurs, surtêtes, bulles, légende) ; utilisé par Paint et les tests.</summary>
        public void DrawCells(Graphics G)
        {
            ApplyQuality(G);
            G.Clear(BackColor);
            Map map = Account?.Game?.Map;
            if (map == null || !map.HasMapData || Cells == null || Cells.Length == 0)
            {
                StopAnimations();
                frameStates = null;
                DrawWaiting(G, map?.LoadError);
                return;
            }
            GraphicsState saved = G.Save();
            using (var transform = new Matrix(viewScale, 0, 0, viewScale, origin.X, origin.Y)) G.Transform = transform;
            // Lot X33 : décor tactique pendant un combat quand Fights.TacticMode est actif.
            ApplyTacticView();
            if (artwork != null) artwork.DrawGround(G);
            // Placement d'un combat : cellules de départ de l'équipe 0 en rouge, de l'équipe 1 en bleu, comme le client.
            var fight = Account?.Game?.Fight;
            HashSet<short> redStarts = null, blueStarts = null;
            if (fight != null && fight.IsPlacement)
            {
                redStarts = new HashSet<short>(fight.TeamPlacementCells(0)); blueStarts = new HashSet<short>(fight.TeamPlacementCells(1));
            }
            // Un PNG absent reste visible comme diagnostic, les cellules gardant la géométrie réelle de la carte.
            foreach (UserMapCell cell in Cells)
            {
                if (worldPolygons == null) break;
                bool noScenery = artwork == null || !artwork.HasGroundArtwork(cell.id);
                if (noScenery)
                {
                    Color fallback = cell.State == CellState.WALKABLE ? Color.FromArgb(90, 184, 183, 137)
                        : cell.State == CellState.INTERACTIVE ? Color.FromArgb(120, 180, 151, 89)
                        : Color.FromArgb(55, 83, 80, 58);
                    using (var brush = new SolidBrush(fallback)) G.FillPolygon(brush, worldPolygons[cell.id]);
                }
                if (ShowGrid || noScenery)
                    using (var pen = new Pen(Color.FromArgb(70, 67, 62, 40), 1 / viewScale)) G.DrawPolygon(pen, worldPolygons[cell.id]);
                if (redStarts != null && (redStarts.Contains(cell.id) || blueStarts.Contains(cell.id)))
                    using (var start = new SolidBrush(redStarts.Contains(cell.id) ? Color.FromArgb(110, 255, 0, 0) : Color.FromArgb(110, 0, 0, 255)))
                        G.FillPolygon(start, worldPolygons[cell.id]);
            }
            // Zones GDZ (lot X7) : au-dessus des cellules, sous les effets et les acteurs, comme le calque des zones du client.
            if (fight != null && fight.IsInFight) FightZoneLayer.Draw(G, fight.Zones, map.MapCells, worldPolygons, 1 / Math.Max(.01f, viewScale));
            // Portée du sort armé (lot X8) : même calque Zone du client, puis sélection (chemin) et pointeur au-dessus.
            DrawSpellRange(G);
            DrawAllowedZone(G); // lot X33 : cases ciblables (option AdvancedLineOfSight)
            // Couche Ground des effets (lot AN1) : après les cellules, sous tout le reste.
            effects.Draw(G, effectView, EffectLayer.Ground);
            DrawPathPreview(G);
            DrawPointer(G);
            ActorVisualState[] actors = GetActorVisualStates();
            frameStates = actors;
            // Profondeur du client : objets à cellule × 100, sprites à cellule × 100 + 30 (dessinés après l'objet de leur cellule) ;
            // effets de la couche Depth intercalés (Order 2 derrière l'acteur de la cellule, 4 devant).
            IEnumerable<BotMapArtwork.DepthLayer> layers = actors.Where(actor => actor.IsVisible).Select(actor =>
                new BotMapArtwork.DepthLayer { Depth = actor.Depth, Order = 3, Draw = graphics => DrawActor(graphics, actor) })
                .Concat(effects.DepthLayers(effectView)).Concat(SelectionDepthLayers());
            if (artwork != null) artwork.DrawDepthScene(G, layers);
            else foreach (BotMapArtwork.DepthLayer layer in layers.OrderBy(layer => layer.Depth).ThenBy(layer => layer.Order)) layer.Draw?.Invoke(G);
            G.Restore(saved);
            if (ShowCellId)
                foreach (UserMapCell cell in Cells)
                {
                    using (var backing = new SolidBrush(Color.FromArgb(160, 249, 239, 202)))
                        G.FillRectangle(backing, cell.Centre.X - 13, cell.Centre.Y - 8, 26, 16);
                    cell.DrawCell_ID(this, G);
                }
            DrawOverheads(G, actors);
            // Couche Screen (chiffres, bulles d'échec critique) : repère de l'écran, après les surtêtes.
            effects.Draw(G, effectView, EffectLayer.Screen);
            DrawMapLegend(G);
            DrawCursorOverlay(G);
        }

        private void DrawWaiting(Graphics graphics, string error)
        {
            using (var font = new Font("Segoe UI", 13, FontStyle.Bold))
            using (var brush = new SolidBrush(Color.FromArgb(92, 88, 65)))
            using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                graphics.DrawString(error ?? "La carte apparaîtra après la sélection du personnage.", font, brush,
                    new RectangleF(28, Height / 2f - 45, Math.Max(1, Width - 56), 65), format);
        }

        private void DrawMapLegend(Graphics graphics)
        {
            string text = "Molette : zoom · Glisser avec le bouton du milieu : déplacer la vue";
            if (MissingAssetCount > 0 || artwork?.LoadedAssetCount == 0 || artworkError != null)
                text = ArtworkStatus + "\n" + text;
            Size size = TextRenderer.MeasureText(text, Font, new Size(Math.Max(1, Width - 20), 0), TextFormatFlags.WordBreak);
            var rectangle = new Rectangle(8, Math.Max(0, Height - size.Height - 15), Math.Min(Width - 16, size.Width + 14), size.Height + 7);
            using (var brush = new SolidBrush(Color.FromArgb(210, 233, 223, 181))) graphics.FillRectangle(brush, rectangle);
            TextRenderer.DrawText(graphics, text, Font, new Rectangle(rectangle.X + 6, rectangle.Y + 3, rectangle.Width - 12, rectangle.Height - 6),
                Color.FromArgb(78, 72, 47), TextFormatFlags.WordBreak);
        }

        /// <summary>
        /// Déplacement visuel de l'acteur <paramref name="id"/> le long de <paramref name="path"/> en <paramref name="d"/> ms :
        /// la durée de chaque pas et l'allure (marche ou course) suivent le minutage du client pour cet acteur
        /// (<see cref="AnimDuration"/>), ramené à la durée donnée.
        /// </summary>
        public void AddAnimations(int id, List<Cell> path, int d, AnimationType T)
        {
            if (path == null || path.Count < 2) return;
            AddAnimations(id, path, AnimDuration.Compute(path, ProfileOf(id)), d, T);
        }

        /// <summary>Déplacement visuel avec un minutage déjà calculé (hors du fil de l'interface par l'appelant).</summary>
        public void AddAnimations(int id, List<Cell> path, AnimDuration timing, AnimationType T) =>
            AddAnimations(id, path, timing, timing?.Total ?? 0, T);

        private void AddAnimations(int id, List<Cell> path, AnimDuration timing, int total, AnimationType type)
        {
            if (path == null || path.Count < 2 || !ShowAnimations || Cells == null || path.Any(c => c == null || c.CellID < 0 || c.CellID >= Cells.Length))
                return;
            short[] ids = path.Select(cell => cell.CellID).ToArray();
            if (Anim.TryGetValue(id, out Animations previous) && previous.Matches(ids)) return;
            CancelAnimation(id);
            var points = ids.Select(cellId => WorldCenter(cellId)).ToArray();
            var directions = new int[path.Count - 1];
            for (int index = 1; index < path.Count; index++)
            {
                int direction = timing != null && timing.StepCount == directions.Length ? timing.Directions[index - 1] : -1;
                if (direction < 0)
                {
                    try { direction = path[index].GetCharDirection(path[index - 1]) - 'a'; }
                    catch (Exception) { direction = index > 1 ? directions[index - 2] : 1; } // deux fois la même cellule
                }
                directions[index - 1] = ActorOrientation.Normalize(direction);
            }
            double[] steps = Animations.ScaleSteps(timing, directions.Length, total);
            Anim[id] = new Animations(id, ids, points, directions, steps, timing?.Mode ?? MoveMode.Walk, type, animationClock());
            // Le client interrompt l'émote d'un sprite qui se met en marche.
            bubbles.RemoveEmote(id); staleEntryEmotes.Add(id);
            StartTimer(); Invalidate();
        }

        private MoveProfile ProfileOf(int id) => MovementProfile(Account, id);

        public void CancelAnimation(int id)
        {
            if (Anim.TryRemove(id, out Animations previous)) previous.Dispose();
            Invalidate();
        }

        public void RefreshMap()
        {
            if (Account?.Game?.Map == null)
                return;
            StopAnimations();
            Cell[] MapCells = Account.Game.Map.MapCells;
            if (MapCells == null)
                return;
            foreach (Cell cell in MapCells)
            {
                if (cell == null || cell.CellID < 0 || cell.CellID >= Cells.Length) continue;
                Cells[cell.CellID].State = CellState.NO_WALKABLE;
                if (cell.IsWalkable())
                    Cells[cell.CellID].State = CellState.WALKABLE;
                if (!cell.LineofSight && !cell.IsWalkable())
                    Cells[cell.CellID].State = CellState.OBSTACLE;
                if (cell.IsTrigger())
                    Cells[cell.CellID].State = CellState.TRIGGER;
                if (cell.IsInteractiveCell())
                    Cells[cell.CellID].State = CellState.INTERACTIVE;
            }
            Invalidate();
        }

        public UserMapCell GetCell(Point point)
        {
            if (!ClientRectangle.Contains(point)) return null;
            return Cells?.Reverse().FirstOrDefault(cell => cell.Points != null && pointPoly(cell.Points, point));
        }

        public bool pointPoly(Point[] polygon, Point point)
        {
            if (polygon == null || polygon.Length < 3) return false;
            int sign = 0;
            for (int i = 0; i < polygon.Length; i++)
            {
                Point start = polygon[i], end = polygon[(i + 1) % polygon.Length];
                long cross = (long)(end.X - start.X) * (point.Y - start.Y)
                    - (long)(end.Y - start.Y) * (point.X - start.X);
                if (cross == 0) continue;
                int current = cross > 0 ? 1 : -1;
                if (sign != 0 && sign != current) return false;
                sign = current;
            }
            return sign != 0;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // Lot X8 : plus de bordure de survol ; le client montre le pointeur, le chemin et la croix d'interdiction.
            DrawCells(e.Graphics);
            base.OnPaint(e);
        }

        protected override void OnResize(EventArgs e)
        {
            DrawGrille();
            base.OnResize(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (panning)
            {
                pan = new PointF(dragPan.X + e.X - dragStart.X, dragPan.Y + e.Y - dragStart.Y);
                if (Math.Abs(e.X - dragStart.X) + Math.Abs(e.Y - dragStart.Y) > 3) movedDuringClick = true;
                cursorPoint = e.Location;
                UpdateViewport(); Invalidate(); base.OnMouseMove(e); return;
            }
            if (MouseIn && Math.Abs(e.X - dragStart.X) + Math.Abs(e.Y - dragStart.Y) > 3) movedDuringClick = true;
            ActorVisualState actor = HitTest(e.Location);
            UpdateHover(actor);
            Cursor wanted = actor != null && spellTargets == null ? Cursors.Hand : BaseCursor;
            if (Cursor != wanted) Cursor = wanted;
            UserMapCell hover = GetCell(e.Location);
            if (hover != CellH)
            {
                CellH = hover;
                UpdatePointer();
                CellHovered?.Invoke(hover);
            }
            MoveCursorOverlay(e.Location);
            UpdateCellTip(actor == null ? hover : null);
            base.OnMouseMove(e);
        }

        /// <summary>
        /// Infobulle de cellule réservée à ce que la surtête ne dit pas : raison d'une cible de sort refusée et nom d'un
        /// objet interactif. Les acteurs ont leur surtête, comme dans le client.
        /// </summary>
        private void UpdateCellTip(UserMapCell hover)
        {
            string text = null;
            if (hover != null && Account?.Game?.Map != null)
            {
                if (spellTargets != null)
                {
                    string reason = SpellTargetReason?.Invoke(hover.id);
                    text = "Cellule " + hover.id.ToString(CultureInfo.InvariantCulture) + " · "
                        + (string.IsNullOrEmpty(reason) ? "cible valide pour le sort sélectionné." : reason);
                }
                else
                {
                    Cell cell = Account.Game.Map.GetCellFromId(hover.id);
                    if (cell?.IsInteractiveCell() == true)
                        text = cell.Interactives?.Interactive?.Name ?? "Objet interactif";
                }
            }
            string key = text == null ? null : hover.id.ToString(CultureInfo.InvariantCulture) + "|" + text;
            if (key == hoverTipText) return;
            hoverTipText = key;
            hoverTip.Hide(this);
            if (text != null) hoverTip.Show(text, this, hover.Centre.X + 10, hover.Centre.Y + 10, 2500);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            CellH = null;
            UpdateHover(null);
            UpdateCellTip(null);
            if (!panning) { Cursor = BaseCursor; MoveCursorOverlay(null); }
            UpdatePointer();
            SetPathPreview(null);
            CellHovered?.Invoke(null);
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            dragStart = e.Location; dragPan = pan; movedDuringClick = false;
            panning = e.Button == MouseButtons.Middle || (e.Button == MouseButtons.Left && (ModifierKeys & Keys.Control) != 0);
            // Glisser de la vue (ajout du bot) : flèche du système et quatre flèches du navigateur de la carte du monde (lot X8).
            if (panning) { Capture = true; Cursor = BaseCursor; UpdateCellTip(null); MoveCursorOverlay(e.Location); }
            CellBottom = GetCell(e.Location);
            MouseIn = true;
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (MouseIn && !panning && !movedDuringClick)
            {
                ActorVisualState actor = ActorClicked == null ? null : HitTest(e.Location);
                if (actor != null)
                {
                    SetPathPreview(null);
                    ActorClicked(actor.Entity, (short)actor.CellId, e.Button, ModifierKeys & (Keys.Shift | Keys.Control));
                }
                else
                {
                    UserMapCell clicked = GetCell(e.Location);
                    if (clicked != null) { SetPathPreview(null); OnCellclicked(clicked, e.Button, clicked != CellBottom); }
                }
            }
            if (panning) { Capture = false; Cursor = BaseCursor; DisplayStateChanged?.Invoke(); }
            panning = false;
            MoveCursorOverlay(ClientRectangle.Contains(e.Location) ? e.Location : (Point?)null);
            MouseIn = false;
            CellBottom = null;
            base.OnMouseUp(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            ZoomAt(zoom * Math.Pow(1.2, e.Delta / 120.0), e.Location);
            base.OnMouseWheel(e);
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keyData)
        {
            // + et - du pavé numérique restent aux raccourcis MAXI / MINI du chat (Shortcuts) : ProcessCmdKey passe avant le KeyPreview.
            if (keyData == Keys.Home) { Fit(); return true; }
            if (keyData == Keys.Oemplus) { ZoomIn(); return true; }
            if (keyData == Keys.OemMinus) { ZoomOut(); return true; }
            return base.ProcessCmdKey(ref message, keyData);
        }
    }
}
