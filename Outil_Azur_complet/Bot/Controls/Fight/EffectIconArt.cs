using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Tool_BotProtocol.Game.Combats;

namespace Outil_Azur_complet.Bot.Controls.Fight
{
    /// <summary>
    /// Icône d'un effet de combat, composée comme <c>EffectIcon</c> du client 1.34 : symbole <c>Icon_&lt;c&gt;</c>
    /// d'<c>effectsicons.swf</c> (c = caractéristique de l'effet, <c>c</c> de <c>effects.xml</c>), fond <c>_mcbackground</c>
    /// recoloré selon l'opérateur (« + » bleu 0x0000FF, « - » rouge 0xFF0000, « * » vert 0x00FF00, blanc sinon) et signe
    /// <c>Icon+</c>, <c>Icon-</c> ou <c>Icon*</c> centré en (1, 1), qui déborde donc de 3 pixels en haut et à gauche.
    /// Les PNG de <c>ressources/Bot/EffectIcons</c> sont lus et composés hors du fil de l'interface ; le dessin ne lit que le
    /// cache. Une caractéristique sans symbole (le client n'attache alors rien) ou un fichier absent ne dessine rien.
    /// </summary>
    internal static class EffectIconArt
    {
        /// <summary>Côté de l'icône dans le client (symbole de 16 × 16).</summary>
        internal const int IconSize = 16;
        /// <summary>Débordement du signe en haut et à gauche : centre en (1, 1), demi-côté de 4.</summary>
        internal const int SignOverhang = 3;
        /// <summary><c>EffectsOverHead.ICON_WIDTH</c> : pas entre deux icônes au-dessus d'un combattant.</summary>
        internal const int OverheadStep = 20;
        private const int Scale = 2;
        private const string FamilyName = "EffectIcons";

        private sealed class Entry { internal Bitmap Image; }

        private static readonly object sync = new object();
        private static readonly Dictionary<string, Entry> composed = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private static readonly Dictionary<string, List<WeakReference<Control>>> pending = new Dictionary<string, List<WeakReference<Control>>>(StringComparer.Ordinal);
        private static int generation;

        /// <summary>Couleur du fond selon l'opérateur (<c>COLOR_PLUS</c>, <c>COLOR_MINUS</c>, <c>COLOR_FACTOR</c>) ; null : fond laissé blanc.</summary>
        internal static int? BackgroundColor(string op)
        {
            switch (op) { case "+": return 0x0000FF; case "-": return 0xFF0000; case "*": return 0x00FF00; default: return null; }
        }

        /// <summary>Nom du PNG du signe de l'opérateur, ou null (aucun signe).</summary>
        internal static string SignName(string op)
        {
            switch (op) { case "+": return "plus"; case "-": return "moins"; case "*": return "fois"; default: return null; }
        }

        private static string Key(int characteristic, string op) =>
            characteristic.ToString(CultureInfo.InvariantCulture) + "|" + (SignName(op) ?? string.Empty);

        /// <summary>
        /// Icône composée déjà prête (échelle 2 : 38 × 38, l'icône de 16 × 16 commence en (6, 6)), sinon null : la composition
        /// part alors sur le pool de threads et <paramref name="owner"/> est redessiné à son arrivée. Null aussi quand le client
        /// n'a pas de symbole pour cette caractéristique. Ne touche jamais le disque depuis le fil appelant.
        /// </summary>
        internal static Bitmap TryGet(int? characteristic, string op, Control owner)
        {
            if (!characteristic.HasValue || characteristic.Value < 0) return null;
            string key = Key(characteristic.Value, op);
            int started;
            lock (sync)
            {
                Entry entry;
                if (composed.TryGetValue(key, out entry)) return entry.Image;
                List<WeakReference<Control>> waiting;
                bool reading = pending.TryGetValue(key, out waiting);
                if (!reading) pending[key] = waiting = new List<WeakReference<Control>>();
                if (owner != null) waiting.Add(new WeakReference<Control>(owner));
                if (reading) return null;
                started = generation;
            }
            int value = characteristic.Value;
            Task.Factory.StartNew(() =>
            {
                Bitmap image = null;
                try { image = Compose(value, op); }
                catch (Exception error) when (!(error is OutOfMemoryException)) { image = null; }
                List<WeakReference<Control>> owners;
                lock (sync)
                {
                    pending.TryGetValue(key, out owners); pending.Remove(key);
                    if (started == generation) composed[key] = new Entry { Image = image };
                    else { image?.Dispose(); image = null; }
                }
                if (owners == null) return;
                foreach (WeakReference<Control> reference in owners)
                {
                    Control control;
                    if (reference.TryGetTarget(out control)) ItemAssets.Redraw(control);
                }
            }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
            return null;
        }

        /// <summary>Vrai quand on sait si l'icône existe (composition terminée, ou caractéristique sans symbole possible).</summary>
        internal static bool IsResolved(int? characteristic, string op)
        {
            if (!characteristic.HasValue || characteristic.Value < 0) return true;
            lock (sync) return composed.ContainsKey(Key(characteristic.Value, op));
        }

        /// <summary>Icône d'un effet (caractéristique et opérateur de <c>effects.xml</c>).</summary>
        internal static Bitmap TryGet(FightEffect effect, Control owner) => effect == null ? null : TryGet(effect.Characteristic, effect.Operator, owner);

        /// <summary>
        /// Dessine l'icône composée de sorte que le symbole de 16 × 16 remplisse <paramref name="icon"/> ; le signe déborde
        /// en haut à gauche. Renvoie faux si l'image n'est pas (encore) disponible.
        /// </summary>
        internal static bool Draw(Graphics graphics, Bitmap image, Rectangle icon)
        {
            if (image == null) return false;
            float unit = icon.Width / (float)IconSize;
            var target = new RectangleF(icon.X - SignOverhang * unit, icon.Y - SignOverhang * unit, (IconSize + SignOverhang) * unit, (IconSize + SignOverhang) * unit);
            GraphicsState state = graphics.Save();
            try
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                lock (image) graphics.DrawImage(image, target);
            }
            finally { graphics.Restore(state); }
            return true;
        }

        /// <summary>Oublie les icônes composées (tests : changement de dossier des ressources). Les images rendues restent valides pour qui les tient.</summary>
        internal static void Reset() { lock (sync) { composed.Clear(); generation++; } }

        /// <summary>Lecture des PNG et composition (pool de threads) ; null si le symbole de la caractéristique manque.</summary>
        private static Bitmap Compose(int characteristic, string op)
        {
            string name = characteristic.ToString(CultureInfo.InvariantCulture);
            Bitmap icon = ClientAssets.Get(FamilyName, name);
            if (icon == null) return null;
            Bitmap background = ClientAssets.Get(FamilyName, name + "_fond");
            string signName = SignName(op);
            Bitmap sign = signName == null ? null : ClientAssets.Get(FamilyName, signName);
            int side = (IconSize + SignOverhang) * Scale, origin = SignOverhang * Scale;
            var image = new Bitmap(side, side, PixelFormat.Format32bppArgb);
            Bitmap tinted = null;
            try
            {
                int? color = BackgroundColor(op);
                if (background != null && color.HasValue) tinted = ClientAssets.Tinted(background, color.Value);
                using (Graphics graphics = Graphics.FromImage(image))
                {
                    graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                    graphics.PixelOffsetMode = PixelOffsetMode.Half;
                    var place = new Rectangle(origin, origin, IconSize * Scale, IconSize * Scale);
                    if (tinted != null) graphics.DrawImage(tinted, place);
                    else if (background != null) lock (background) graphics.DrawImage(background, place);
                    lock (icon) graphics.DrawImage(icon, place);
                    if (sign != null)
                    {
                        int width, height;
                        lock (sign) { width = sign.Width; height = sign.Height; }
                        // attachMovie(…, {_x: 1, _y: 1}) : le signe est centré sur son origine, posée en (1, 1) de l'icône.
                        float center = origin + 1 * Scale;
                        lock (sign) graphics.DrawImage(sign, new RectangleF(center - width / 2f, center - height / 2f, width, height));
                    }
                }
                return image;
            }
            catch { image.Dispose(); throw; }
            finally { tinted?.Dispose(); }
        }
    }
}
