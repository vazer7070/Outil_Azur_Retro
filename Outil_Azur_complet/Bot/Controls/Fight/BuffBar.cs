using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Tool_BotProtocol.Game.Accounts;
using Tool_BotProtocol.Game.Perso.Inventory;

namespace Outil_Azur_complet.Bot.Controls.Fight
{
    /// <summary>Une case de la barre des envoûtements : position d'inventaire (20 à 27), objet et cadre dans la barre.</summary>
    public sealed class BuffSlot
    {
        internal BuffSlot(int position, InventoryObjects item, Rectangle bounds) { Position = position; Item = item; Bounds = bounds; }
        /// <summary>Position d'inventaire de l'objet (<c>_ctr20</c> à <c>_ctr27</c> du client).</summary>
        public int Position { get; }
        public InventoryObjects Item { get; }
        /// <summary>Cadre de la case dans le contrôle.</summary>
        public Rectangle Bounds { get; }
    }

    /// <summary>
    /// Barre des envoûtements du client 1.34 (<c>UI_Buff</c>, classe <c>Buff</c>) : les objets d'inventaire placés par le
    /// serveur aux positions 20 à 27 (bonbon, bénédiction, malédiction, personnage suiveur, objet de rôle…), une case de
    /// 20 × 20 par position, <c>_ctr20</c> à droite et <c>_ctr27</c> à gauche comme sur la scène du client (x 650 à 490, y 0).
    /// Survol : nom de l'objet et ses effets ; clic : fiche de l'objet (<c>BuffInfos</c>). La barre suit l'option « Buff »
    /// (<see cref="ShowBuffs"/>, raccourci <c>BUFF</c>) et n'apparaît que si une position est occupée. Les effets de combat,
    /// eux, sont montrés par la ligne de temps et la fiche du combattant. Le fond ne peut pas laisser voir la carte
    /// (contrôle WinForms opaque) : le contrôle se réduit aux cases occupées. Les événements de l'inventaire arrivent sur le
    /// fil réseau : tout passe par <see cref="BotUi.OnUi"/>.
    /// <para>La fiche est un <see cref="ItemTooltip"/> posé sous la barre dans le même parent (elle suit donc la fenêtre et
    /// disparaît avec elle). Dans le client, <c>BuffInfos</c> reste ouverte (<c>bStayIfPresent</c>) jusqu'à ses boutons Fermer ;
    /// la fiche du bot n'en a pas : un clic sur elle, ou un second clic sur la même case, la referme (choix du bot).</para>
    /// </summary>
    public sealed class BuffBar : Control
    {
        /// <summary>Positions d'inventaire montrées (<c>LAST_CONTAINER = 27</c>).</summary>
        public const int FirstPosition = 20, LastPosition = 27;
        /// <summary>Côté d'une case et largeur de <c>UI_Buff</c> (de <c>_ctr27</c> en x 490 au bord droit de <c>_ctr20</c> en x 670).</summary>
        public const int CellSize = 20, BarWidth = 180;
        /// <summary>Largeur de la fiche d'un objet ouverte par un clic, et écart entre la barre et elle.</summary>
        public const int DetailWidth = 300, DetailGap = 2;
        /// <summary>Abscisse de chaque case dans la barre, de la position 20 à la position 27 (<c>_ctr&lt;n&gt;._x</c> − 490).</summary>
        private static readonly int[] SlotLeft = { 160, 137, 114, 91, 68, 45, 22, 0 };

        private readonly ToolTip tips = new ToolTip { InitialDelay = 300, ReshowDelay = 100 };
        private ItemTooltip detailView;
        private Accounts account;
        private InventoryClass inventory;
        private List<BuffSlot> slots = new List<BuffSlot>();
        private bool showBuffs = true;
        private int hovered = -1, offset;
        private int anchorRight, anchorTop;
        private string shownTip;

        public BuffBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            BackColor = BotUi.Frame; ForeColor = BotUi.Ink; Font = BotFonts.Get(7, FontStyle.Bold); TabStop = false; Visible = false; Cursor = Cursors.Hand;
            Name = "buff-bar"; AccessibleRole = AccessibleRole.List; AccessibleName = "Envoûtements";
            Size = new Size(CellSize, CellSize);
            ItemAssets.Ensure(this);
        }

        /// <summary>Clic sur une case occupée : la fiche de l'objet vient d'être demandée.</summary>
        public event EventHandler<BuffSlot> SlotClicked;

        /// <summary>Cases occupées, de la position 20 à la position 27.</summary>
        public IReadOnlyList<BuffSlot> Slots => slots;
        /// <summary>Option « Buff » du client (<c>OPTION_BUFF</c>) : faux cache la barre même si des positions sont occupées.</summary>
        public bool ShowBuffs
        {
            get => showBuffs;
            set { if (showBuffs == value) return; showBuffs = value; if (!value) CloseDetails(); UpdateVisibility(); }
        }
        /// <summary>Objet dont la fiche a été demandée par le dernier clic (null après <see cref="CloseDetails"/>).</summary>
        public ItemSheet Details { get; private set; }
        /// <summary>Fiche affichée sous la barre, dans le même parent ; null tant qu'aucun clic ne l'a ouverte, cachée une fois refermée.</summary>
        public ItemTooltip DetailView => detailView;

        /// <summary>Abscisse d'une case dans <c>UI_Buff</c> (0 à 160), ou -1 hors des positions 20 à 27.</summary>
        public static int SlotOffset(int position) => position < FirstPosition || position > LastPosition ? -1 : SlotLeft[position - FirstPosition];

        /// <summary>Associe la barre à l'inventaire du personnage (fil de l'interface) ; <c>null</c> la détache.</summary>
        public void Bind(Accounts value)
        {
            Release();
            account = value;
            inventory = value?.Game?.character?.Inventory;
            if (inventory != null) inventory.RefreshInventory += OnInventoryChanged;
            RefreshFromInventory();
        }

        /// <summary>Retire l'abonnement à l'inventaire (fermeture de la fenêtre) ; peut être appelé plusieurs fois.</summary>
        public void Release()
        {
            if (inventory != null) inventory.RefreshInventory -= OnInventoryChanged;
            inventory = null; account = null;
            CloseDetails();
        }

        private void OnInventoryChanged(bool full) => BotUi.OnUi(this, RefreshFromInventory);

        /// <summary>Relit les positions 20 à 27 de l'inventaire et recalcule les cases (fil de l'interface).</summary>
        public void RefreshFromInventory()
        {
            if (IsDisposed || Disposing) return;
            var found = new SortedDictionary<int, InventoryObjects>();
            InventoryClass current = inventory;
            if (current != null)
            {
                try
                {
                    foreach (InventoryObjects item in current.Objets.ToArray())
                    {
                        if (item == null) continue;
                        int position = (int)item.position;
                        if (position >= FirstPosition && position <= LastPosition && !found.ContainsKey(position)) found[position] = item;
                    }
                }
                catch (InvalidOperationException) { /* Inventaire modifié pendant la lecture : le prochain événement relira. */ }
            }
            // Le contrôle se réduit à l'étendue des cases occupées : de la plus à gauche (position la plus haute) à la plus à droite.
            offset = found.Count == 0 ? 0 : found.Keys.Min(position => SlotOffset(position));
            int right = found.Count == 0 ? CellSize : found.Keys.Max(position => SlotOffset(position)) + CellSize;
            var list = new List<BuffSlot>();
            foreach (KeyValuePair<int, InventoryObjects> pair in found)
                list.Add(new BuffSlot(pair.Key, pair.Value, new Rectangle(SlotOffset(pair.Key) - offset, 0, CellSize, CellSize)));
            slots = list;
            hovered = -1; ShowTip(null);
            if (Details != null && !list.Any(slot => slot.Item.Inventory_ID == Details.InventoryId)) CloseDetails();
            Size = new Size(Math.Max(CellSize, right - offset), CellSize);
            AccessibleName = list.Count == 0 ? "Envoûtements" : "Envoûtements : " + string.Join(", ", list.Select(slot => slot.Item.Name));
            Place(anchorRight, anchorTop);
            UpdateVisibility();
            Invalidate();
        }

        private void UpdateVisibility()
        {
            bool visible = showBuffs && slots.Count > 0;
            if (Visible != visible) Visible = visible;
            if (visible) BringToFront();
        }

        /// <summary>
        /// Pose la barre : <paramref name="right"/> est le bord droit de <c>UI_Buff</c> (celui de la case 20) dans le parent,
        /// <paramref name="top"/> son haut. Le contrôle ne couvre que les cases occupées.
        /// </summary>
        public void Place(int right, int top)
        {
            anchorRight = right; anchorTop = top;
            var place = new Point(Math.Max(0, right - BarWidth + offset), Math.Max(0, top));
            if (Location != place) Location = place;
            if (Details != null && detailView != null && detailView.Visible) PlaceDetails();
        }

        /// <summary>Case sous le point (repère du contrôle), ou <c>null</c>.</summary>
        public BuffSlot SlotAt(Point point) => slots.FirstOrDefault(slot => slot.Bounds.Contains(point));

        /// <summary>Texte du survol, comme <c>Buff.over</c> du client : le nom de l'objet puis ses effets, un par ligne.</summary>
        public static string Describe(InventoryObjects item)
        {
            if (item == null) return string.Empty;
            var text = new System.Text.StringBuilder(string.IsNullOrEmpty(item.Name) ? "Objet " + item.ID.ToString(CultureInfo.InvariantCulture) : item.Name);
            foreach (string line in ItemEffects.DescribeAll(item.Stats)) text.Append('\n').Append(line);
            return text.ToString();
        }

        /// <summary>Simule le clic sur la case d'une position (tests, raccourci) ; faux si elle est vide ou la barre cachée.</summary>
        public bool ClickSlot(int position)
        {
            BuffSlot slot = slots.FirstOrDefault(entry => entry.Position == position);
            if (slot == null || !showBuffs) return false;
            OpenDetails(slot);
            return true;
        }

        /// <summary>Ferme la fiche ouverte par un clic (<c>BuffInfos</c>, boutons Fermer du client).</summary>
        public void CloseDetails()
        {
            Details = null;
            if (detailView != null && !detailView.IsDisposed && detailView.Visible) detailView.Visible = false;
        }

        private void OpenDetails(BuffSlot slot)
        {
            ItemSheet sheet = ItemSheet.From(slot.Item);
            // Second clic sur la même case : la fiche se referme (choix du bot, sa fiche n'a pas les boutons Fermer de BuffInfos).
            if (Details != null && sheet != null && Details.InventoryId == sheet.InventoryId) { CloseDetails(); return; }
            Details = sheet;
            ShowTip(null);
            if (sheet == null) CloseDetails(); else ShowDetailView(sheet);
            SlotClicked?.Invoke(this, slot);
        }

        /// <summary>Pose la fiche de l'objet sous la barre, dans son parent (fenêtre <c>BuffInfos</c> du client : un <c>ItemViewer</c>).</summary>
        private void ShowDetailView(ItemSheet sheet)
        {
            Control parent = Parent;
            if (parent == null || parent.IsDisposed || !Visible) return;
            if (detailView == null || detailView.IsDisposed)
            {
                detailView = new ItemTooltip { AutoHeight = false, Visible = false, Name = "buff-infos", Cursor = Cursors.Hand, TabStop = false };
                detailView.MouseUp += OnDetailMouseUp;
            }
            if (detailView.Parent != parent) parent.Controls.Add(detailView);
            detailView.Show(sheet);
            PlaceDetails();
            detailView.Visible = true;
            detailView.BringToFront();
        }

        /// <summary>
        /// Cadre de la fiche : sous la case de son objet, <see cref="DetailWidth"/> de large, sans dépasser le bord droit de
        /// <c>UI_Buff</c> (la barre est en haut à droite de la carte, à gauche du volet ouvert) ni le bas du parent.
        /// </summary>
        private void PlaceDetails()
        {
            Control parent = Parent;
            if (detailView == null || detailView.IsDisposed || Details == null || parent == null) return;
            BuffSlot slot = slots.FirstOrDefault(entry => entry.Item.Inventory_ID == Details.InventoryId);
            int width = Math.Max(detailView.MinimumSize.Width, Math.Min(DetailWidth, parent.ClientSize.Width - 8));
            int top = Bottom + DetailGap;
            int height = Math.Max(detailView.MinimumSize.Height, Math.Min(detailView.PreferredHeightFor(width), parent.ClientSize.Height - top - 4));
            int left = Math.Max(4, Math.Min(Left + (slot == null ? 0 : slot.Bounds.Left), Math.Max(anchorRight, Right) - width));
            var place = new Rectangle(left, top, width, height);
            if (detailView.Bounds != place) detailView.Bounds = place;
        }

        private void OnDetailMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            CloseDetails(); Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics graphics = e.Graphics;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            for (int index = 0; index < slots.Count; index++)
            {
                BuffSlot slot = slots[index];
                Rectangle cell = slot.Bounds;
                Image back = ItemAssets.Cached("case-inventaire");
                if (back != null) graphics.DrawImage(back, cell);
                else
                {
                    using (var fill = new SolidBrush(BotUi.PaperLight)) graphics.FillRectangle(fill, cell);
                    using (var pen = new Pen(BotUi.Gold)) graphics.DrawRectangle(pen, cell.X, cell.Y, cell.Width - 1, cell.Height - 1);
                }
                Image icon = ItemIcons.TryGet(slot.Item.ID, this);
                if (icon != null) ClientAssets.DrawFit(graphics, icon, Rectangle.Inflate(cell, -1, -1));
                else TextRenderer.DrawText(graphics, ItemCellPainter.Initials(slot.Item.Name), Font, cell, BotUi.Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
                bool open = Details != null && Details.InventoryId == slot.Item.Inventory_ID;
                if (index == hovered || open)
                    using (var pen = new Pen(open ? BotUi.Olive : BotUi.Gold, 2)) graphics.DrawRectangle(pen, cell.X + 1, cell.Y + 1, cell.Width - 2, cell.Height - 2);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            BuffSlot slot = SlotAt(e.Location);
            int index = slot == null ? -1 : slots.IndexOf(slot);
            if (index == hovered) return;
            hovered = index;
            ShowTip(slot == null || Details != null ? null : Describe(slot.Item));
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hovered != -1) { hovered = -1; Invalidate(); }
            ShowTip(null);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            BuffSlot slot = SlotAt(e.Location);
            if (slot != null) OpenDetails(slot); else CloseDetails();
            Invalidate();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible) { ShowTip(null); CloseDetails(); }
        }

        private void ShowTip(string text)
        {
            text = text ?? string.Empty;
            if (text == (shownTip ?? string.Empty)) return;
            shownTip = text;
            tips.SetToolTip(this, text);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Release(); tips.Dispose();
                if (detailView != null) { detailView.MouseUp -= OnDetailMouseUp; detailView.Dispose(); detailView = null; }
            }
            base.Dispose(disposing);
        }
    }
}
