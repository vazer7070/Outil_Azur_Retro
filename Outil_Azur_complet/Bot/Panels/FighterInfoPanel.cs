using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Outil_Azur_complet.Bot.Controls.Fight;
using Tool_BotProtocol.Game;
using Tool_BotProtocol.Game.Combats;
using Tool_BotProtocol.Game.Exchanges;

namespace Outil_Azur_complet.Bot.Panels
{
    /// <summary>
    /// Fiche d'un combattant, fenêtre <c>PlayerInfos</c> du client 1.34 ouverte par un clic sur un portrait de la ligne de temps
    /// (un second clic sur le même portrait la referme, <see cref="ToggleFighter"/>) :
    /// titre « Effets nom (Niv. n) » (<c>EFFECTS</c>, <c>LEVEL_SMALL</c>) et liste de ses effets, une ligne par effet comme
    /// <c>PlayerInfosEffectsItem</c> (icône <see cref="EffectIconArt"/>, nom du sort, tours restants, description ; la
    /// description du sort au survol). Le bot ajoute au-dessus ce que le client montre dans le bandeau au survol du sprite :
    /// points de vie, PA, PM, résistances (<see cref="Fights.GetResistances"/>) et états. Les effets viennent de
    /// <see cref="Fights.GetShownEffects"/> ; le volet suit <see cref="Fights.CombatChanged"/> (fil réseau, repassé sur le fil de
    /// l'interface) et se referme à la fin du combat, comme <c>unloadUIComponent("PlayerInfos")</c> dans <c>Game.onLeave</c>.
    /// </summary>
    public sealed class FighterInfoPanel : GamePanel
    {
        private static readonly string[] ElementNames = { "Neutre", "Terre", "Feu", "Eau", "Air" };
        private Fights fight;
        private int fighterId;
        private string fighterName = string.Empty;
        private int fighterLevel = -1;
        private Label summary, resistances, states;
        private FighterEffectList list;
        private Control close;

        public override string Title => fighterId == 0 ? Text("EFFECTS", "Effets")
            : Text("EFFECTS", "Effets") + " " + fighterName + (fighterLevel >= 0 ? " (" + Text("LEVEL_SMALL", "Niv.") + fighterLevel.ToString(CultureInfo.InvariantCulture) + ")" : string.Empty);
        public override Image Icon => ClientAssets.Icon("icone-pvp", 24);

        /// <summary>Combattant montré ; 0 quand la fiche est vide.</summary>
        public int FighterId => fighterId;
        /// <summary>Effets listés, dans l'ordre des lignes.</summary>
        public IReadOnlyList<FightEffect> Effects => list?.Effects ?? new FightEffect[0];
        /// <summary>Ligne « PV · PA · PM » ; vide sans combattant.</summary>
        public string SummaryText => summary?.Text ?? string.Empty;
        /// <summary>Ligne des résistances (éléments en %, esquives PA et PM).</summary>
        public string ResistancesText => resistances?.Text ?? string.Empty;
        /// <summary>Ligne des états ; vide sans état.</summary>
        public string StatesText => states?.Text ?? string.Empty;
        /// <summary>Liste des effets (dessin, survol), pour les tests.</summary>
        public FighterEffectList EffectList => list;

        private static string Text(string key, string fallback) => ExchangeRegistry.Text(key, fallback);

        protected override Control CreateView()
        {
            var page = Page();
            summary = MakeLabel(string.Empty, 9.5f, true);
            resistances = MakeLabel(string.Empty, 8.5f);
            states = MakeLabel(string.Empty, 8.5f);
            foreach (Label label in new[] { summary, resistances, states })
            {
                label.AutoSize = false; label.Dock = DockStyle.Top; label.Height = 20; label.AutoEllipsis = true;
                label.TextAlign = ContentAlignment.MiddleLeft; label.ForeColor = BotUi.Ink; label.BackColor = Color.Transparent;
            }
            resistances.Height = 36; states.ForeColor = BotUi.Muted;
            summary.Name = "fighter-summary"; resistances.Name = "fighter-resistances"; states.Name = "fighter-states";
            var rule = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = BotUi.Gold, Margin = new Padding(0) };
            list = new FighterEffectList { Dock = DockStyle.Top };
            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = BotUi.PaperLight, Margin = new Padding(0) };
            scroll.Controls.Add(list);
            close = MakeButton(Text("CLOSE", "Fermer"), (s, e) => Host?.RequestClose(this), false, 84);
            // Ordre d'ajout : le dernier contrôle Dock.Top ajouté se place en haut.
            page.Controls.Add(scroll);
            page.Controls.Add(rule);
            page.Controls.Add(states);
            page.Controls.Add(resistances);
            page.Controls.Add(summary);
            page.Controls.Add(BotUi.Actions(close));
            return page;
        }

        protected override void OnBind(GameClass game)
        {
            fight = game.Fight;
            if (fight == null) return;
            fight.CombatChanged += OnCombatChanged;
            fight.CombatFinished += OnCombatFinished;
        }

        protected override void OnUnbind(GameClass game)
        {
            if (fight != null) { fight.CombatChanged -= OnCombatChanged; fight.CombatFinished -= OnCombatFinished; }
            fight = null; fighterId = 0;
        }

        private void OnCombatChanged() => OnUi(() => { if (fighterId != 0 && Host != null && Host.IsOpen(this)) RefreshView(); });
        private void OnCombatFinished() => OnUi(CloseFiche);

        private void CloseFiche()
        {
            fighterId = 0;
            if (Host != null && Host.IsOpen(this)) Host.Close(this);
        }

        /// <summary>
        /// Clic sur le portrait d'un combattant, comme <c>TimelineItem.onRelease</c> du client :
        /// <c>loadUIComponent("PlayerInfos", …, {bForceLoad: combattant différent})</c>. La fiche affichée pour ce même combattant
        /// se referme (composant présent sans <c>bForceLoad</c> : déchargé, rien n'est rechargé) ; sinon elle s'ouvre, ou passe à
        /// ce combattant. Une fiche restée sous un autre volet du tiroir revient devant au lieu de se fermer. Renvoie vrai si la
        /// fiche est affichée après l'appel (fil de l'interface).
        /// </summary>
        public bool ToggleFighter(int id)
        {
            if (id != 0 && fighterId == id && Host != null && !Host.IsDisposed && ReferenceEquals(Host.Current, this))
            {
                Host.Close(this);
                return false;
            }
            return ShowFighter(id);
        }

        /// <summary>
        /// Ouvre la fiche d'un combattant (fil de l'interface) ; faux hors combat ou s'il est inconnu. Un second appel pour le
        /// même combattant garde la fiche ouverte et la rafraîchit (la bascule du clic est dans <see cref="ToggleFighter"/>).
        /// </summary>
        public bool ShowFighter(int id)
        {
            Fights current = fight;
            if (current == null || !current.IsInFight || id == 0 || !current.Fighters.ContainsKey(id)) return false;
            fighterId = id;
            ReadIdentity(current);
            if (Host != null && !Host.IsDisposed) Host.Show(this); else RefreshView();
            return true;
        }

        private bool ReadIdentity(Fights current)
        {
            CombatFighter fighter;
            if (!current.Fighters.TryGetValue(fighterId, out fighter)) return false;
            // Les noms de monstres des textes du client finissent parfois par une espace (« Sac Animé ») : elle doublerait celle du titre.
            fighterName = string.IsNullOrWhiteSpace(fighter.Name) ? "Combattant #" + fighterId.ToString(CultureInfo.InvariantCulture) : fighter.Name.Trim();
            fighterLevel = fighter.Level;
            return true;
        }

        public override void RefreshView()
        {
            if (list == null) return;
            Fights current = fight;
            CombatFighter fighter = null;
            if (current == null || fighterId == 0 || !current.IsInFight || !current.Fighters.TryGetValue(fighterId, out fighter))
            {
                summary.Text = fighterId == 0 ? "Cliquez sur un portrait de la ligne de temps." : string.Empty;
                resistances.Text = string.Empty; states.Text = string.Empty; states.Visible = false;
                list.SetEffects(new FightEffect[0]);
                return;
            }
            ReadIdentity(current);
            summary.Text = Summary(fighter, current);
            resistances.Text = DescribeResistances(current.GetResistances(fighterId));
            int[] active = current.GetStates(fighterId);
            states.Text = active.Length == 0 ? string.Empty : Text("STATES", "États") + " : " + string.Join(", ", active.Select(Fights.GetStateName));
            states.Visible = active.Length > 0;
            list.SetEffects(current.GetShownEffects(fighterId));
        }

        private static string Summary(CombatFighter fighter, Fights current)
        {
            var parts = new List<string>();
            if (fighter.IsDead) parts.Add("Hors de combat");
            else if (fighter.Life >= 0)
                parts.Add(fighter.Life.ToString(CultureInfo.InvariantCulture) + (fighter.MaximumLife > 0 ? " / " + fighter.MaximumLife.ToString(CultureInfo.InvariantCulture) : string.Empty) + " PV");
            if (fighter.ActionPoints >= 0) parts.Add(fighter.ActionPoints.ToString(CultureInfo.InvariantCulture) + " PA");
            if (fighter.MovementPoints >= 0) parts.Add(fighter.MovementPoints.ToString(CultureInfo.InvariantCulture) + " PM");
            if (fighter.IsSummoned || fighter.SummonerId != 0)
            {
                CombatFighter summoner;
                string by = fighter.SummonerId != 0 && current.Fighters.TryGetValue(fighter.SummonerId, out summoner) && !string.IsNullOrEmpty(summoner.Name) ? " (" + summoner.Name + ")" : string.Empty;
                parts.Add(Text("SUMMONED_CREATURE", "Créature invoquée") + by);
            }
            return string.Join(" · ", parts);
        }

        /// <summary>
        /// Les sept résistances dans l'ordre du client : neutre, terre, feu, eau, air en %, puis esquives des pertes de PA et de PM.
        /// « Résistances inconnues » quand ni le serveur ni les textes ne les donnent (monstre sans <c>monsters.xml</c>).
        /// </summary>
        public static string DescribeResistances(int[] values)
        {
            if (values == null || values.Length < 5) return Text("RESISTANCES", "Résistances") + " inconnues";
            var elements = new List<string>();
            for (int index = 0; index < 5; index++) elements.Add(ElementNames[index] + " " + values[index].ToString(CultureInfo.InvariantCulture) + " %");
            string text = string.Join(" · ", elements);
            if (values.Length >= 7)
                text += "\nEsquive PA " + values[5].ToString(CultureInfo.InvariantCulture) + " % · Esquive PM " + values[6].ToString(CultureInfo.InvariantCulture) + " %";
            return text;
        }
    }

    /// <summary>
    /// Liste des effets de la fiche d'un combattant, aux mesures de <c>UI_PlayerInfosEffectsItem</c> (ligne de 35 px : icône de
    /// 16 × 16 en (4, 4), nom du sort en (22, 0), tours restants à droite, description en (22, 15)) sur parchemin. La hauteur
    /// suit le nombre de lignes (le volet fait défiler). Aucune lecture de fichier sur le fil de l'interface : les icônes
    /// arrivent par <see cref="EffectIconArt"/>.
    /// </summary>
    public sealed class FighterEffectList : Control
    {
        /// <summary>Hauteur d'une ligne (<c>UI_PlayerInfosEffectsItem</c> : 300 × 35).</summary>
        public const int RowHeight = 35;
        private const int IconLeft = 4, IconTop = 4, TextLeft = 22, DescriptionTop = 15, TurnsWidth = 90;
        private readonly ToolTip tips = new ToolTip { InitialDelay = 300, ReshowDelay = 100, AutoPopDelay = 12000 };
        private IReadOnlyList<FightEffect> effects = new FightEffect[0];
        private int hovered = -1;

        public FighterEffectList()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            BackColor = BotUi.PaperLight; ForeColor = BotUi.Ink; Font = BotFonts.Get(8.5f); TabStop = false;
            Name = "fighter-effects"; AccessibleRole = AccessibleRole.List; AccessibleName = "Effets du combattant";
            Height = RowHeight;
        }

        /// <summary>Effets affichés, un par ligne.</summary>
        public IReadOnlyList<FightEffect> Effects => effects;

        /// <summary>Texte de la colonne « tours restants » d'une ligne (<c>remainingTurnStr</c> : « dernier tour » au dernier).</summary>
        public static string TurnsText(FightEffect effect) => effect == null ? string.Empty : effect.RemainingText(true);
        /// <summary>Nom du sort d'une ligne (<c>spellName</c>) ; vide quand le serveur n'a pas donné de sort (effet reçu par <c>GA</c> seul).</summary>
        public static string SpellText(FightEffect effect) => effect == null ? string.Empty : effect.SpellName;
        /// <summary>Description d'une ligne (<c>Effect.description</c>).</summary>
        public static string DescriptionText(FightEffect effect)
        {
            if (effect == null) return string.Empty;
            string text = effect.Describe();
            return text.Length > 0 ? text : "Effet " + effect.EffectId.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Remplace les lignes (fil de l'interface).</summary>
        public void SetEffects(IReadOnlyList<FightEffect> value)
        {
            effects = value ?? new FightEffect[0];
            hovered = -1; tips.SetToolTip(this, string.Empty);
            Height = Math.Max(1, effects.Count) * RowHeight;
            AccessibleName = effects.Count == 0 ? ExchangeRegistry.Text("NO_EFFECTS", "Aucun effet")
                : "Effets du combattant : " + string.Join(" ; ", effects.Select(DescriptionText));
            Invalidate();
        }

        /// <summary>Cadre de la ligne d'indice donné.</summary>
        public Rectangle RowBounds(int index) => new Rectangle(0, index * RowHeight, Width, RowHeight);
        /// <summary>Cadre de l'icône (16 × 16) de la ligne d'indice donné.</summary>
        public Rectangle IconBounds(int index) => new Rectangle(IconLeft, index * RowHeight + IconTop, EffectIconArt.IconSize, EffectIconArt.IconSize);
        /// <summary>Vrai quand les icônes de toutes les lignes sont composées ou reconnues absentes (tests, captures).</summary>
        public bool IconsResolved => effects.All(effect => EffectIconArt.IsResolved(effect.Characteristic, effect.Operator));

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            if (effects.Count == 0)
            {
                TextRenderer.DrawText(graphics, ExchangeRegistry.Text("NO_EFFECTS", "Aucun effet"), Font, new Rectangle(TextLeft, 0, Math.Max(1, Width - TextLeft), RowHeight), BotUi.Muted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                return;
            }
            Font bold = BotFonts.Get(8.5f, FontStyle.Bold);
            for (int index = 0; index < effects.Count; index++)
            {
                FightEffect effect = effects[index];
                Rectangle row = RowBounds(index);
                if (!e.ClipRectangle.IntersectsWith(row)) continue;
                if (index == hovered) using (var glow = new SolidBrush(Color.FromArgb(60, BotUi.Olive))) graphics.FillRectangle(glow, row);
                else if (index % 2 == 1) using (var band = new SolidBrush(BotUi.Paper)) graphics.FillRectangle(band, row);
                EffectIconArt.Draw(graphics, EffectIconArt.TryGet(effect, this), IconBounds(index));
                int turnsLeft = Math.Max(TextLeft + 40, row.Width - TurnsWidth - 4);
                TextRenderer.DrawText(graphics, SpellText(effect), bold, new Rectangle(TextLeft, row.Y, Math.Max(1, turnsLeft - TextLeft), DescriptionTop + 1), BotUi.Ink,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                TextRenderer.DrawText(graphics, TurnsText(effect), Font, new Rectangle(turnsLeft, row.Y, Math.Max(1, row.Width - turnsLeft - 4), DescriptionTop + 1), BotUi.Muted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                TextRenderer.DrawText(graphics, DescriptionText(effect), Font, new Rectangle(TextLeft, row.Y + DescriptionTop, Math.Max(1, row.Width - TextLeft - 4), RowHeight - DescriptionTop - 1), BotUi.Ink,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                using (var rule = new Pen(Color.FromArgb(90, BotUi.Gold))) graphics.DrawLine(rule, row.Left, row.Bottom - 1, row.Right, row.Bottom - 1);
            }
        }

        /// <summary>Infobulle d'une ligne : la description du sort d'origine (<c>spellDescription</c>), sinon la description de l'effet.</summary>
        public string TipFor(int index)
        {
            if (index < 0 || index >= effects.Count) return string.Empty;
            string spell = effects[index].SpellDescription;
            return spell.Length > 0 ? spell : DescriptionText(effects[index]);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int index = e.Y < 0 || effects.Count == 0 ? -1 : e.Y / RowHeight;
            if (index >= effects.Count) index = -1;
            if (index == hovered) return;
            hovered = index;
            tips.SetToolTip(this, TipFor(index));
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hovered == -1) return;
            hovered = -1; tips.SetToolTip(this, string.Empty); Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) tips.Dispose();
            base.Dispose(disposing);
        }
    }
}
