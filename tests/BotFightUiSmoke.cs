using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Outil_Azur_complet.Bot;
using Outil_Azur_complet.Bot.Controls;
using Outil_Azur_complet.Bot.Controls.Banner;
using Outil_Azur_complet.Bot.Controls.Fight;
using Outil_Azur_complet.Bot.Interfaces;
using Outil_Azur_complet.Bot.Panels;
using Tool_BotProtocol.Config;
using Tool_BotProtocol.Frames.Messages;
using Tool_BotProtocol.Game.Accounts;
using Tool_BotProtocol.Game.Chat;
using Tool_BotProtocol.Game.Combats;
using Tool_BotProtocol.Game.Data;
using Tool_BotProtocol.Game.Maps;
using Tool_BotProtocol.Game.Perso.Spells;
using Tool_BotProtocol.Utils.Crypto;

// Interface de combat (lot F12b) dans une fenêtre de jeu hors de l'écran, contre un serveur fictif local et une carte
// synthétique, sans capture de fenêtre : menu de placement (GJK champs 2 et 3, Prêt → GR1, Annuler → GQ), options d'équipe
// (fN / fH / fS émis, état suivi par Go±, fP masqué sans groupe, boutons réduits après GS), drapeau (Gf43|7 dessiné, bouton
// puis clic → Gf5, Échap), ligne de temps (GTL → 3 portraits, GTR → GT et cadre, GTS → tour et chrono, GTF, mort retirée,
// GTL mal formé ignoré, dessin hors écran), « Abandonner » (boîte Non puis Oui → GQ, spectateur → GQ direct), GV, résultat
// GE (PvM avec bonus d'étoiles et objets, PvP avec les colonnes d'honneur, GE illisible sans volet). Lot X1 : case ² du corps à corps
// (poing DefaultCC, visée, cellules à portée, GA303 au clic, Échap, SH0) et clic sur un ennemi adjacent sans sort choisi → GA303.
// Lot X9 : défis (Gd → colonne d'icônes du client avec infobulles, détail au clic, « voir la cible » → Gdi3 limité à une demande
// par seconde, bouton affiche / cache, GdOK / GdKO → symboles d'état et lignes du chat), puis « Bonus de challenges » du résultat GE.
// Lot X10 : invoqués groupés dans la ligne de temps (80 %, fond, bouton replier), survol d'un portrait → icônes d'effets au-dessus
// du combattant, clic → fiche du combattant (effets GIE / GA, tours restants, résistances, états ; visée → GA303), barre des
// envoûtements (objets en position 20 à 27, option « Buff », raccourci BUFF).
internal static class BotFightUiSmoke
{
    [STAThread]
    private static void Main()
    {
        AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
        {
            string path = Path.Combine(TestPaths.ApplicationBin, new AssemblyName(e.Name).Name + ".dll");
            if (!File.Exists(path)) path = Path.ChangeExtension(path, "exe");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        };
        var uiErrors = new List<Exception>();
        Application.ThreadException += (s, e) => uiErrors.Add(e.Exception);
        try
        {
            Application.EnableVisualStyles(); Run();
            Check(uiErrors.Count == 0, "Interface errors: " + string.Join(" / ", uiErrors.Select(e => e.GetType().Name + " " + e.Message)));
            Console.WriteLine("OK: menu de placement GR1/GQ, clip « prêt » et icônes d'options par combattant, zones GDZ, invisibilité GA;150 (lot X7), options fN/fH/fS et Go±, drapeau Gf, ligne de temps GTL/GTR/GTS/GTF, corps à corps (case ², SH0, clic sur un ennemi adjacent) → GA303, abandon confirmé → GQ, spectateur, résultat GE PvM/PvP, bouton du mode tactique local (lot X33), défis Gd/GdOK/GdKO (colonne, détail, Gdi, chat, bonus du résultat ; lot X9), invoqués groupés et bouton replier de la ligne de temps, fiche du combattant et icônes d'effets, barre des envoûtements et raccourci BUFF (lot X10)");
        }
        catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    }

    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static object Get(object target, string field) => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
    /// <summary>Propriété d'une case de la barre (<c>SpellShortcutButton</c> est interne à l'application).</summary>
    private static bool Flag(Button slot, string property) => (bool)slot.GetType().GetProperty(property).GetValue(slot);
    private static string Badge(Button slot) => (string)slot.GetType().GetProperty("Badge").GetValue(slot);
    private static void PumpUntil(Func<bool> done, string what, int seconds = 6)
    {
        DateTime end = DateTime.UtcNow.AddSeconds(seconds);
        while (!done()) { if (DateTime.UtcNow > end) throw new TimeoutException("Fight UI loopback timed out: " + what); Application.DoEvents(); Thread.Sleep(5); }
        Application.DoEvents();
    }
    private static void Click(Control control) => typeof(Control).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(control, new object[] { EventArgs.Empty });
    private static void Complete(Task task) { PumpUntil(() => task.IsCompleted, "task"); task.GetAwaiter().GetResult(); }
    private static void Feed(Accounts account, string packet) { Complete(MessagesReception.ReceptionAsync(account.Connexion, packet)); }
    /// <summary>Paquet traité sur un autre fil, comme ceux du serveur : les contrôles créés masqués doivent quand même se mettre à jour.</summary>
    private static void FeedFromNetwork(Accounts account, string packet) { Complete(Task.Run(() => MessagesReception.ReceptionAsync(account.Connexion, packet))); }
    private static string Read(Socket socket)
    {
        PumpUntil(() => socket.Available > 0, "packet");
        using (var stream = new MemoryStream())
        {
            byte[] one = new byte[1];
            while (true) { if (socket.Receive(one) != 1) throw new IOException("Loopback disconnected"); if (one[0] == 0) return Encoding.UTF8.GetString(stream.ToArray()).TrimEnd('\r', '\n'); stream.WriteByte(one[0]); }
        }
    }
    private static void Expect(Socket socket, string packet, string message)
    {
        string read = Read(socket);
        Check(read == packet, message + " (reçu « " + read + " »)");
    }
    private static void NoPacket(Socket socket, string message)
    {
        DateTime end = DateTime.UtcNow.AddMilliseconds(250);
        while (DateTime.UtcNow < end) { Application.DoEvents(); Thread.Sleep(5); }
        Check(socket.Available == 0, message);
    }
    private static IEnumerable<Control> All(Control value) { yield return value; foreach (Control child in value.Controls) foreach (var nested in All(child)) yield return nested; }
    private static void Answer(Form dialog, string button) => All(dialog).OfType<Button>().Single(b => b.Text == button).PerformClick();
    private static void ClickCell(UserMapControl map, short id)
    {
        var point = map.Cells[id].Centre;
        Check(map.GetCell(point) != null && map.GetCell(point).id == id, "Mouse projection points at another cell");
        var e = new MouseEventArgs(MouseButtons.Left, 1, point.X, point.Y, 0);
        typeof(UserMapControl).GetMethod("OnMouseDown", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(map, new object[] { e });
        typeof(UserMapControl).GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(map, new object[] { e });
        Application.DoEvents();
    }
    /// <summary>La souris passe au centre d'une cellule (lot X8 : pointeur, chemin de combat, croix d'interdiction).</summary>
    private static void Hover(UserMapControl map, short id)
    {
        var point = map.Cells[id].Centre;
        typeof(UserMapControl).GetMethod("OnMouseMove", BindingFlags.NonPublic | BindingFlags.Instance)
            .Invoke(map, new object[] { new MouseEventArgs(MouseButtons.None, 0, point.X, point.Y, 0) });
        Application.DoEvents();
    }
    private static string Cell(this ListViewItem item, int column) => item.SubItems[column].Text;
    /// <summary>Pixel du centre d'une cellule après un dessin complet de la vue hors écran (lot X7 : zones GDZ).</summary>
    private static Color PixelOfCell(UserMapControl map, int cellId)
    {
        using (var image = new Bitmap(Math.Max(1, map.Width), Math.Max(1, map.Height)))
        using (Graphics graphics = Graphics.FromImage(image))
        {
            map.DrawCells(graphics);
            Point centre = map.Cells[cellId].Centre;
            return image.GetPixel(centre.X, centre.Y);
        }
    }

    private static void WriteLang(string folder, string family, string body) =>
        File.WriteAllText(Path.Combine(folder, family + ".xml"), "<?xml version='1.0' encoding='utf-8'?>\n<BotLang famille=\"" + family
            + "\" langue=\"fr\" version=\"1\" source=\"" + family + "_fr_1.swf\">\n" + body + "\n</BotLang>\n", new UTF8Encoding(false));
    /// <summary>Événement de souris remis au contrôle comme le ferait la boucle de messages (survol, relâchement).</summary>
    private static void Mouse(Control control, string method, Point point, MouseButtons button = MouseButtons.None)
    {
        typeof(Control).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(MouseEventArgs) }, null)
            .Invoke(control, new object[] { new MouseEventArgs(button, button == MouseButtons.None ? 0 : 1, point.X, point.Y, 0) });
        Application.DoEvents();
    }
    private static Point Middle(Rectangle area) => new Point(area.X + area.Width / 2, area.Y + area.Height / 2);
    /// <summary>Nombre de pixels d'une zone d'un contrôle dessiné hors écran qui satisfont un critère.</summary>
    private static int CountPixels(Control control, Rectangle area, Func<Color, bool> match)
    {
        using (var image = new Bitmap(Math.Max(1, control.Width), Math.Max(1, control.Height)))
        {
            control.DrawToBitmap(image, new Rectangle(0, 0, image.Width, image.Height));
            area.Intersect(new Rectangle(0, 0, image.Width, image.Height));
            int count = 0;
            for (int y = area.Top; y < area.Bottom; y++) for (int x = area.Left; x < area.Right; x++) if (match(image.GetPixel(x, y))) count++;
            return count;
        }
    }

    /// <summary>
    /// Lot X10, au tour du personnage 42 (cellule 3) avec l'allié 43 et le monstre -7 adjacent : invoqués groupés dans la ligne de
    /// temps (<c>GA;181</c> puis <c>GA;999 … GTL</c> : portrait à 80 %, pas de 28 px, fond <c>TimelineItemSummonedBg</c>, bouton
    /// replier), fiche du combattant au clic d'un portrait (titre, effets <c>GIE</c> et <c>GA</c> sans doublon, tours restants,
    /// résistances du grade et esquives, états, icônes d'<c>effectsicons.swf</c>), clic pendant la visée (<c>GA303</c> puis fiche),
    /// icônes d'effets au-dessus du combattant survolé, puis barre des envoûtements (positions 20 à 27 de l'inventaire, option
    /// « Buff », raccourci <c>BUFF</c>). Les textes sont des fichiers synthétiques au format de lang2xml.py.
    /// </summary>
    private static void SummonsEffectsAndBuffs(GameClientFullform form, Accounts account, Socket peer, Fights fight, TimelineControl timeline, UserMapControl map, Cell near)
    {
        string lang = Path.Combine(TestPaths.Work, "x10-ui-lang"); Directory.CreateDirectory(lang);
        foreach (string old in Directory.GetFiles(lang, "*.xml")) File.Delete(old);
        WriteLang(lang, "effects", "<entree table=\"E\" id=\"112\" c=\"16\" d=\"+#1{~1~2 à }#2 dommages de test\" j=\"true\" o=\"+\" />\n"
            + "<entree table=\"E\" id=\"116\" c=\"19\" d=\"-#1{~1~2 à -}#2 portée de test\" j=\"true\" o=\"-\" />\n"
            + "<entree table=\"E\" id=\"118\" c=\"10\" d=\"+#1{~1~2 à }#2 force de test\" j=\"true\" o=\"+\" />\n"
            + "<entree table=\"E\" id=\"125\" c=\"11\" d=\"+#1{~1~2 à }#2 vitalité de test\" j=\"true\" o=\"+\" />\n"
            + "<entree table=\"E\" id=\"160\" c=\"27\" d=\"+#1{~1~2 à }#2 esquive PA de test\" j=\"true\" o=\"+\" />");
        WriteLang(lang, "states", "<entree table=\"ST\" id=\"8\" n=\"Porté de test\" p=\"0\" />");
        WriteLang(lang, "monsters", "<monstre id=\"102\" nom=\"Invoqué de test\" gfx=\"1200\" race=\"0\" alignement=\"-1\" expulsable=\"false\">"
            + "<grade n=\"2\" ap=\"5\" niveau=\"14\" lp=\"40\" mp=\"2\" resistances=\"30,0,-10,7,-45,16,16\" /></monstre>");
        WriteLang(lang, "spells", "<sort id=\"10\" nom=\"Sort de test\" description=\"Description de test.\" />");
        WriteLang(lang, "items", "<type id=\"74\" nom=\"Bonbon de test\" superType=\"13\" />\n"
            + "<objet id=\"8000\" nom=\"Bonbon de test\" type=\"74\" gfx=\"1\" niveau=\"1\" />\n"
            + "<objet id=\"8001\" nom=\"Bénédiction de test\" type=\"74\" gfx=\"2\" niveau=\"1\" />\n"
            + "<objet id=\"8002\" nom=\"Ressource de test\" type=\"74\" gfx=\"3\" niveau=\"1\" />");
        WriteLang(lang, "lang", "<texte cle=\"TURNS\" valeur=\"tours de test\" />\n<texte cle=\"TURN\" valeur=\"tour de test\" />\n"
            + "<texte cle=\"LAST_TURN\" valeur=\"dernier tour de test\" />\n<texte cle=\"INFINIT\" valeur=\"Infini de test\" />");
        Check(LangData.Load(lang) == 6, "Synthetic X10 texts not loaded: " + string.Join(" / ", LangData.LoadWarnings));
        try
        {
            // ------------------------------------------------------------ ligne de temps : invoqués groupés, bouton replier
            Cell[] free = account.Game.Map.MapCells.Where(c => c != null && c.IsActive && c.IsWalkable()
                && !fight.Fighters.Values.Any(f => !f.IsDead && f.CellId == c.CellID)).Take(2).ToArray();
            Check(free.Length == 2 && timeline.Entries.Count == 3 && timeline.SummonedBackgrounds.Count == 0 && !timeline.Collapsed, "No free cell for the summons or timeline not ready");
            int widthBefore = timeline.Width;
            Check(timeline.ToggleBounds.Size == new Size(TimelineControl.ToggleWidth, TimelineControl.ToggleHeight)
                && timeline.ToggleBounds.X > timeline.Entries[2].Bounds.Right && timeline.Width > timeline.ToggleBounds.Right, "Fold button is not at the right of the portraits");
            // StarLoco : GA;181 (GM de l'invoqué, 16 champs) puis GA;999 qui porte le nouvel ordre GTL, l'invoqué après son invocateur.
            Feed(account, "GA;181;42;+" + free[0].CellID + ";1;0;-8;102;-2;1200^100;2;-1;-1;-1;0,0,0,0;30;3;3;0");
            Feed(account, "GA;999;42;GTL|42|-8|43|-7");
            PumpUntil(() => timeline.Entries.Count == 4 && timeline.Entries[1].FighterId == -8 && timeline.SummonedBackgrounds.Count == 1, "summoned fighter after its summoner");
            IReadOnlyList<TimelineEntry> entries = timeline.Entries;
            TimelineEntry owner = entries[0], summon = entries[1], ally = entries[2], monster = entries[3];
            Check(summon.IsSummoned && summon.SummonerId == 42 && summon.Level == 14 && !owner.IsSummoned && !ally.IsSummoned && !monster.IsSummoned && owner.SummonerId == 0,
                "GA;181 did not flag the summoned fighter in the timeline");
            // Timeline.generate : _xscale = _yscale = 80 (30 x 35 → 24 x 28), 2 px plus bas, pas de 28 px après un invoqué.
            Check(summon.Bounds.Size == new Size(24, 28) && owner.Bounds.Size == new Size(TimelineControl.ItemImageWidth, TimelineControl.ItemHeight)
                && summon.Bounds.Y == owner.Bounds.Y + TimelineControl.SummonedHeightDelta && summon.Bounds.X - owner.Bounds.X == TimelineControl.ItemWidth
                && ally.Bounds.X - summon.Bounds.X == TimelineControl.SummonedItemWidth && monster.Bounds.X - ally.Bounds.X == TimelineControl.ItemWidth,
                "Summoned portrait is not laid out at 80 % with the ITEM_SUMMONED_WIDTH step: " + string.Join(" ", entries.Select(entry => entry.Bounds.ToString())));
            Rectangle background = timeline.SummonedBackgrounds[0];
            Check(background.X == owner.Bounds.X && background.Y == owner.Bounds.Y && background.Right == summon.Bounds.Right + 1
                && background.Height == TimelineControl.SummonedBackgroundHeight, "Summoned background does not run from the summoner to its creature: " + background);
            Check(timeline.Describe(summon).EndsWith("Créature invoquée") && !timeline.Describe(owner).Contains("invoquée"), "Portrait tooltip of a summoned fighter: " + timeline.Describe(summon));
            using (var image = new Bitmap(timeline.Width, timeline.Height))
            {
                timeline.DrawToBitmap(image, new Rectangle(0, 0, image.Width, image.Height));
                // Filet du haut du fond (#D5CFAA) au-dessus du portrait réduit, qui commence 2 px plus bas.
                Color rule = image.GetPixel(summon.Bounds.X + 6, background.Y);
                Check(Math.Abs(rule.R - 213) <= 6 && Math.Abs(rule.G - 207) <= 6 && Math.Abs(rule.B - 170) <= 6, "Summoned background rule is not #D5CFAA: " + rule);
                Color button = image.GetPixel(timeline.ToggleBounds.X + 1, timeline.ToggleBounds.Y + 1);
                Check(button.R > 240 && Math.Abs(button.G - 102) <= 12 && button.B < 20, "Fold button is not the orange of the client: " + button);
            }
            // Second invoqué du même invocateur : le fond s'allonge ; rangé après un autre combattant, il ouvre un second fond.
            Feed(account, "GA;181;42;+" + free[1].CellID + ";1;0;-9;102;-2;1200^100;2;-1;-1;-1;0,0,0,0;40;5;2;0");
            Feed(account, "GA;999;42;GTL|42|-8|-9|43|-7");
            PumpUntil(() => timeline.Entries.Count == 5 && timeline.Entries[2].FighterId == -9, "second summoned fighter");
            entries = timeline.Entries;
            Check(timeline.SummonedBackgrounds.Count == 1 && timeline.SummonedBackgrounds[0].X == entries[0].Bounds.X
                && timeline.SummonedBackgrounds[0].Right == entries[2].Bounds.Right + 1 && entries[2].Bounds.X - entries[1].Bounds.X == TimelineControl.SummonedItemWidth
                && entries[3].Bounds.X - entries[2].Bounds.X == TimelineControl.SummonedItemWidth, "Two summoned fighters do not share one background");
            Feed(account, "GA;999;42;GTL|42|-8|43|-9|-7");
            PumpUntil(() => timeline.SummonedBackgrounds.Count == 2, "one background per summoner");
            entries = timeline.Entries;
            Check(entries[3].FighterId == -9 && timeline.SummonedBackgrounds[1].X == entries[2].Bounds.X && timeline.SummonedBackgrounds[1].Right == entries[3].Bounds.Right + 1
                && timeline.SummonedBackgrounds[0].Right == entries[1].Bounds.Right + 1, "Second summoned background does not start at the previous regular portrait");
            // _btnOpenClose : replié, seul le bouton reste (layout_mc._visible = false) ; un second clic remontre les portraits.
            int widthOpen = timeline.Width;
            Check(widthOpen == widthBefore + 2 * TimelineControl.SummonedItemWidth, "Timeline width does not follow the summoned portraits");
            Mouse(timeline, "OnMouseUp", Middle(timeline.ToggleBounds), MouseButtons.Left);
            Check(timeline.Collapsed && timeline.Visible && timeline.Width < TimelineControl.ItemWidth && timeline.Entries.Count == 5
                && timeline.EntryAt(Middle(timeline.Entries[0].Bounds)) == null && !timeline.ClickFighter(42), "Folded timeline still answers on its portraits");
            Mouse(timeline, "OnMouseUp", Middle(timeline.ToggleBounds), MouseButtons.Left);
            Check(!timeline.Collapsed && timeline.Width == widthOpen && timeline.EntryAt(Middle(timeline.Entries[0].Bounds)) != null, "Timeline did not unfold");
            Feed(account, "GA;999;42;GTL|42|-8|-9|43|-7");
            PumpUntil(() => timeline.SummonedBackgrounds.Count == 1, "summoned fighters back after their summoner");

            // ------------------------------------------------------------ fiche du combattant : clic sur un portrait
            // StarLoco annonce un bonus par GIE puis par GA : la fiche ne le montre qu'une fois ; GA;116 n'a pas de GIE.
            Feed(account, "GIE112;-8;5;;;;3;10"); Feed(account, "GA;112;42;-8,5,3"); Feed(account, "GA;116;42;-8,1,2");
            Check(fight.GetModerator(-8, Fights.DamagesCharacteristic) == 5 && fight.GetModerator(-8, 19) == -1, "Moderators of the summoned fighter");
            FighterInfoPanel card = form.Panels.Get<FighterInfoPanel>();
            Check(card != null && !form.Panels.IsOpen(card) && card.FighterId == 0, "Fighter card is not registered or already open");
            Mouse(timeline, "OnMouseUp", Middle(timeline.Entries[1].Bounds), MouseButtons.Left);
            PumpUntil(() => form.Panels.Current == card && card.FighterId == -8, "fighter card after a click on the portrait");
            string summonName = fight.Fighters[-8].Name;
            // PlayerInfos : EFFECTS + " " + nom + " (" + LEVEL_SMALL + niveau + ")", sans espace après « Niv. ».
            Check(card.Title == "Effets " + summonName + " (Niv.14)", "Fighter card title: " + card.Title);
            Check(card.Effects.Count == 2 && card.Effects[0].EffectId == 112 && card.Effects[0].Source == FightEffectSource.EffectPacket
                && card.Effects[1].EffectId == 116 && card.Effects[1].Source == FightEffectSource.GameAction,
                "Fighter card effects: " + string.Join(",", card.Effects.Select(effect => effect.Source + ":" + effect.EffectId)));
            FighterEffectList list = card.EffectList;
            Check(FighterEffectList.SpellText(card.Effects[0]) == "Sort de test" && FighterEffectList.TurnsText(card.Effects[0]) == "3 tours de test"
                && FighterEffectList.DescriptionText(card.Effects[0]) == "+5 dommages de test (3 tours de test)" && list.TipFor(0) == "Description de test.",
                "First effect row: " + FighterEffectList.SpellText(card.Effects[0]) + " / " + FighterEffectList.TurnsText(card.Effects[0]) + " / " + FighterEffectList.DescriptionText(card.Effects[0]));
            Check(FighterEffectList.SpellText(card.Effects[1]) == "" && FighterEffectList.TurnsText(card.Effects[1]) == "2 tours de test"
                && FighterEffectList.DescriptionText(card.Effects[1]) == "-1 portée de test (2 tours de test)" && list.TipFor(1) == "-1 portée de test (2 tours de test)" && list.TipFor(5) == "",
                "Second effect row: " + FighterEffectList.DescriptionText(card.Effects[1]));
            Check(card.SummaryText.Contains("30") && card.SummaryText.Contains(" PV · 3 PA · 3 PM · Créature invoquée (Personnage de test)"), "Fighter card summary: " + card.SummaryText);
            // Résistances du grade 2 de monsters.xml (le GM de combat d'un monstre StarLoco n'en porte pas), puis esquive PA de GA;160.
            Check(card.ResistancesText == "Neutre 30 % · Terre 0 % · Feu -10 % · Eau 7 % · Air -45 %\nEsquive PA 16 % · Esquive PM 16 %", "Fighter card resistances: " + card.ResistancesText);
            Check(card.StatesText == "", "States shown without any state: " + card.StatesText);
            FeedFromNetwork(account, "GA;160;42;-8,10,2"); FeedFromNetwork(account, "GA;950;42;-8,8,1");
            PumpUntil(() => card.Effects.Count == 3 && card.ResistancesText.EndsWith("Esquive PA 26 % · Esquive PM 16 %") && card.StatesText == "États : Porté de test",
                "fighter card follows the fight (packets received on the network thread)");
            Check(list.Height == 3 * FighterEffectList.RowHeight && list.Width > 150 && list.RowBounds(2).Y == 70 && list.IconBounds(1) == new Rectangle(4, 39, 16, 16),
                "Effect rows are not laid out like UI_PlayerInfosEffectsItem: " + list.Size);
            // Icônes d'effectsicons.swf composées hors du fil de l'interface : fond bleu pour « + », rouge pour « - » (EffectIcon.initialize).
            CountPixels(list, list.IconBounds(0), color => false);
            PumpUntil(() => list.IconsResolved, "effect icons composed off the UI thread");
            Func<Color, bool> blue = color => color.B > 150 && color.R < 110 && color.G < 110, red = color => color.R > 150 && color.G < 110 && color.B < 110;
            int blueFirst = CountPixels(list, list.IconBounds(0), blue), redFirst = CountPixels(list, list.IconBounds(0), red);
            int redSecond = CountPixels(list, list.IconBounds(1), red), blueSecond = CountPixels(list, list.IconBounds(1), blue);
            Check(blueFirst >= 60 && redFirst * 4 < blueFirst && redSecond >= 60 && blueSecond * 4 < redSecond,
                "Effect icon backgrounds are not tinted by the operator: + " + blueFirst + " blue / " + redFirst + " red, - " + redSecond + " red / " + blueSecond + " blue");
            // Second clic sur le même portrait : la fiche se referme (TimelineItem.onRelease : bForceLoad faux pour le même combattant,
            // loadUIComponent décharge alors le composant présent sans le recharger) ; un troisième clic la rouvre, sans doublon.
            Check(timeline.ClickFighter(-8) && !form.Panels.IsOpen(card) && form.Panels.Current != card, "Second click on the same portrait did not close the fighter card");
            Check(timeline.ClickFighter(-8) && form.Panels.Current == card && card.FighterId == -8 && form.Panels.Stack.Count(panel => panel == card) == 1 && card.Effects.Count == 3,
                "Third click did not reopen the fighter card");
            // Restée sous un autre volet, la fiche revient devant au lieu de se fermer ; ShowFighter ne bascule jamais.
            form.Panels.Show(form.Panels.Get<StatsPanel>());
            Check(form.Panels.Current is StatsPanel && form.Panels.IsOpen(card) && timeline.ClickFighter(-8) && form.Panels.Current == card, "Card under another panel was closed instead of raised");
            form.Panels.Close(form.Panels.Get<StatsPanel>());
            Check(card.ShowFighter(-8) && form.Panels.Current == card && !card.ToggleFighter(-8) && !form.Panels.IsOpen(card) && card.ToggleFighter(-8) && form.Panels.Current == card
                && !card.ToggleFighter(999) && form.Panels.Current == card && card.FighterId == -8, "ShowFighter / ToggleFighter");

            // ------------------------------------------------------------ survol d'un portrait : icônes d'effets au-dessus du combattant
            Check(form.Map.EffectsFighterId == null && timeline.HoveredEntry == null, "Effects shown above a fighter without hovering its portrait");
            PumpUntil(() => map.GetActorVisualState(-8) != null && map.GetActorVisualState(-8).IsVisible, "summoned fighter drawn on the map");
            Func<int> blueOnMap = () =>
            {
                using (var image = new Bitmap(Math.Max(1, map.Width), Math.Max(1, map.Height)))
                using (Graphics graphics = Graphics.FromImage(image))
                {
                    map.DrawCells(graphics);
                    int count = 0;
                    for (int y = 0; y < image.Height; y++) for (int x = 0; x < image.Width; x++) if (blue(image.GetPixel(x, y))) count++;
                    return count;
                }
            };
            int blueBefore = blueOnMap();
            Mouse(timeline, "OnMouseMove", Middle(timeline.Entries[1].Bounds));
            Check(timeline.HoveredEntry != null && timeline.HoveredEntry.FighterId == -8 && form.Map.EffectsFighterId == -8 && timeline.Cursor == Cursors.Hand,
                "Hovering a portrait does not show the effects of its fighter");
            IReadOnlyList<KeyValuePair<FightEffect, int>> overhead = UserMapControl.EffectOverheadIcons(fight.GetShownEffects(-8));
            Check(overhead.Count == 3 && overhead[0].Key.EffectId == 112 && overhead.All(icon => icon.Value == 1)
                && UserMapControl.EffectOverheadIcons(fight.GetShownEffects(-8).Concat(fight.GetShownEffects(-8))).All(icon => icon.Value == 2)
                && UserMapControl.EffectOverheadIcons(null).Count == 0, "Overhead effect icons are not one per effect number with its count");
            int blueHovered = blueOnMap();
            Check(blueHovered >= blueBefore + 40, "Effect icons are not drawn above the hovered fighter: " + blueBefore + " -> " + blueHovered);
            Mouse(timeline, "OnMouseMove", Middle(timeline.Entries[0].Bounds));
            Check(timeline.HoveredEntry.FighterId == 42 && form.Map.EffectsFighterId == 42, "Hover did not follow the mouse to another portrait");
            typeof(Control).GetMethod("OnMouseLeave", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(timeline, new object[] { EventArgs.Empty });
            Check(timeline.HoveredEntry == null && form.Map.EffectsFighterId == null && blueOnMap() == blueBefore, "Effect icons stay after the mouse left the timeline");

            // ------------------------------------------------------------ clic pendant la visée : le portrait vaut la cellule du combattant
            Feed(account, "GTM|42;0;100;8;3;3;;100");
            Check(form.ProcessShortcut(Keys.Oem7) && form.Map.SelectedSpellId == Fights.CloseCombatSpellId, "SH0 does not select the close combat before the portrait click");
            Check(timeline.ClickFighter(-7), "Portrait of the monster not found");
            Expect(peer, "GA303" + near.CellID, "Click on a portrait while aiming does not cast on its fighter");
            PumpUntil(() => card.FighterId == -7 && form.Panels.Current == card && card.Effects.Count == 0, "fighter card of the targeted monster");
            Check(card.Title == "Effets " + fight.Fighters[-7].Name && card.ResistancesText == "Résistances inconnues" && list.Height == FighterEffectList.RowHeight,
                "Card of a monster without texts: " + card.Title + " / " + card.ResistancesText);
            Feed(account, "GAS42"); Feed(account, "GA;300;42;0," + near.CellID + ",0,1"); Feed(account, "GA;102;42;42,-4"); Feed(account, "GAF0|42");
            Expect(peer, "GKK0", "GAF of the attack sent from the timeline not acknowledged");
            Feed(account, "GA;102;42;42,-0");
            PumpUntil(() => form.Map.SelectedSpellId == null && !fight.IsActionPending, "aim released after the portrait click");
            // Sans visée, le clic n'envoie rien : seule la fiche change.
            Check(timeline.ClickFighter(42), "Own portrait not found");
            PumpUntil(() => card.FighterId == 42, "own fighter card");
            NoPacket(peer, "A portrait click without aim sent a packet");
            Check(card.Title == "Effets Personnage de test (Niv.25)" && card.ResistancesText.StartsWith("Neutre 0 % · ") && !card.SummaryText.Contains("invoquée"),
                "Own fighter card: " + card.Title + " / " + card.SummaryText);

            // ------------------------------------------------------------ barre des envoûtements (UI_Buff) : positions 20 à 27
            BuffBar buffs = form.Buffs;
            form.Options.Buff = true; Application.DoEvents();
            Check(buffs != null && !buffs.Visible && buffs.Slots.Count == 0 && buffs.ShowBuffs, "Buff bar shown without any item in positions 20 to 27");
            Check(BuffBar.SlotOffset(20) == 160 && BuffBar.SlotOffset(21) == 137 && BuffBar.SlotOffset(26) == 22 && BuffBar.SlotOffset(27) == 0
                && BuffBar.SlotOffset(19) == -1 && BuffBar.SlotOffset(28) == -1, "Buff slots are not at the abscissas of _ctr20 … _ctr27");
            // Objets 20 et 21 aux positions 0x14 = 20 et 0x17 = 23, objet 22 dans le sac (ignoré par la barre).
            FeedFromNetwork(account, "OAKO14~1f40~1~14~7d#a#0#0#0d0+10;15~1f41~1~17~76#5#0#0#0d0+5;16~1f42~3~~");
            PumpUntil(() => buffs.Visible && buffs.Slots.Count == 2, "buff bar after OAK received on the network thread");
            Check(buffs.IsHandleCreated && !buffs.InvokeRequired, "Buff bar got its window handle on the network thread");
            Check(buffs.Slots[0].Position == 20 && buffs.Slots[0].Item.ID == 8000 && buffs.Slots[1].Position == 23 && buffs.Slots[1].Item.ID == 8001
                && buffs.Size == new Size(89, BuffBar.CellSize) && buffs.Slots[1].Bounds == new Rectangle(0, 0, 20, 20) && buffs.Slots[0].Bounds == new Rectangle(69, 0, 20, 20),
                "Buff slots: " + string.Join(" ", buffs.Slots.Select(slot => slot.Position + "@" + slot.Bounds)) + " in " + buffs.Size);
            // Bord droit de UI_Buff (case 20) à 73 px du bord droit de la colonne du groupe, à gauche du volet ouvert ; jamais sur la ligne de temps.
            Func<int> barRight = () => (form.Panels.Visible && form.Panels.Current != null ? form.Panels.Left - 4 : buffs.Parent.ClientSize.Width - 6) - 73;
            Check(buffs.Parent == timeline.Parent && buffs.Right == barRight() && (buffs.Top == 4 || buffs.Top == timeline.Bottom + 4) && !buffs.Bounds.IntersectsWith(timeline.Bounds),
                "Buff bar is not placed like UI_Buff: " + buffs.Bounds + " (expected right " + barRight() + ", timeline " + timeline.Bounds + ")");
            // Buff.over : nom de l'objet puis ses effets.
            Check(BuffBar.Describe(buffs.Slots[0].Item) == "Bonbon de test\n+10 vitalité de test" && BuffBar.Describe(buffs.Slots[1].Item) == "Bénédiction de test\n+5 force de test"
                && BuffBar.Describe(null) == "", "Buff tooltip: " + BuffBar.Describe(buffs.Slots[0].Item));
            Check(buffs.SlotAt(new Point(5, 5)) == buffs.Slots[1] && buffs.SlotAt(new Point(75, 5)) == buffs.Slots[0] && buffs.SlotAt(new Point(40, 5)) == null, "SlotAt does not find the cells");
            Check(CountPixels(buffs, buffs.Slots[0].Bounds, color => color.GetBrightness() > 0.5f) > 60 && CountPixels(buffs, new Rectangle(30, 0, 30, 20), color => color.GetBrightness() > 0.5f) == 0,
                "Buff cells are not drawn, or the gap between two cells is");
            // Clic : fiche de l'objet (BuffInfos), posée sous la case dans le parent de la barre, sans dépasser le bord droit de UI_Buff.
            BuffSlot clicked = null; EventHandler<BuffSlot> onSlot = (s, slot) => clicked = slot; buffs.SlotClicked += onSlot;
            Check(buffs.DetailView == null, "Buff sheet created before any click");
            Mouse(buffs, "OnMouseUp", Middle(buffs.Slots[1].Bounds), MouseButtons.Left);
            Check(clicked != null && clicked.Position == 23 && buffs.Details != null && buffs.Details.TemplateId == 8001 && buffs.Details.Name == "Bénédiction de test"
                && buffs.Details.Effects.SequenceEqual(new[] { "+5 force de test" }), "Click on a buff cell does not open its item sheet");
            ItemTooltip sheetView = buffs.DetailView;
            Check(sheetView != null && sheetView.Visible && sheetView.Parent == buffs.Parent && sheetView.Sheet == buffs.Details && sheetView.Lines.Contains("+5 force de test")
                && sheetView.Top == buffs.Bottom + BuffBar.DetailGap && sheetView.Right <= buffs.Right && sheetView.Width == Math.Min(BuffBar.DetailWidth, buffs.Parent.ClientSize.Width - 8)
                && sheetView.Bottom <= buffs.Parent.ClientSize.Height && sheetView.Height >= 40 && buffs.Parent.Controls.GetChildIndex(sheetView) == 0,
                "Buff sheet is not laid under the bar in its parent: " + (sheetView == null ? "none" : sheetView.Bounds + " visible " + sheetView.Visible) + ", bar " + buffs.Bounds);
            // Second clic sur la même case : refermée (choix du bot, sa fiche n'a pas les boutons Fermer de BuffInfos) ; clic sur la fiche : refermée aussi.
            Mouse(buffs, "OnMouseUp", Middle(buffs.Slots[1].Bounds), MouseButtons.Left);
            Check(buffs.Details == null && !sheetView.Visible, "Second click on the same buff cell kept the sheet");
            Check(buffs.ClickSlot(20) && buffs.Details.TemplateId == 8000 && sheetView.Visible && sheetView.Sheet.TemplateId == 8000 && buffs.DetailView == sheetView
                && !buffs.ClickSlot(25) && buffs.Details.TemplateId == 8000, "ClickSlot on an occupied then on an empty position");
            // Clic sur une autre case : la même fiche passe à cet objet (bStayIfPresent du client : les données changent, la fenêtre reste).
            Check(buffs.ClickSlot(23) && buffs.Details.TemplateId == 8001 && sheetView.Visible && sheetView.Sheet.TemplateId == 8001, "Click on another buff cell did not switch the sheet");
            Mouse(sheetView, "OnMouseUp", new Point(10, 10), MouseButtons.Left);
            Check(buffs.Details == null && !sheetView.Visible, "Click on the buff sheet did not close it");
            Check(buffs.ClickSlot(20) && buffs.Details.TemplateId == 8000 && sheetView.Visible, "Buff sheet not reopened before the option test");
            // Option « Buff » (OPTION_BUFF) et raccourci BUFF (Maj + « - » du pavé numérique, k = 109 c = 2 de shortcuts.xml).
            form.Options.Buff = false;
            PumpUntil(() => !buffs.Visible && buffs.Details == null && !buffs.ShowBuffs && !sheetView.Visible, "option Buff off hides the bar and its sheet");
            Check(buffs.Slots.Count == 2 && !buffs.ClickSlot(20), "Hidden buff bar lost its items or still answers");
            Check(form.ProcessShortcut(Keys.Subtract | Keys.Shift), "Shortcut BUFF (Shift + numpad minus) not handled");
            PumpUntil(() => form.Options.Buff && buffs.Visible, "shortcut BUFF shows the bar again");
            NoPacket(peer, "Buff bar, option or shortcut sent a packet");
            // OM : l'objet quitte la position 20 (sac) ; la barre se réduit à la case 23 sans bouger son ancrage ; OM vers 25 ; OR.
            // La fiche ouverte sur l'objet 20 se referme quand il quitte la barre.
            Check(buffs.ClickSlot(20) && sheetView.Visible && buffs.Details.TemplateId == 8000, "Buff sheet not opened before the object leaves");
            Feed(account, "OM20|");
            PumpUntil(() => buffs.Slots.Count == 1 && buffs.Slots[0].Position == 23, "OM to the bag removes the cell");
            Check(buffs.Width == BuffBar.CellSize && buffs.Left == barRight() - BuffBar.BarWidth + BuffBar.SlotOffset(23) && buffs.Details == null && !sheetView.Visible,
                "Remaining cell moved away from its client abscissa, or the sheet of the removed object stayed: " + buffs.Bounds);
            Feed(account, "OM22|25");
            PumpUntil(() => buffs.Slots.Count == 2 && buffs.Slots[1].Position == 25 && buffs.Slots[1].Item.ID == 8002, "OM to position 25 adds a cell");
            Check(buffs.Width == BuffBar.SlotOffset(23) - BuffBar.SlotOffset(25) + BuffBar.CellSize && buffs.Slots[1].Bounds.X == 0, "Cell of position 25 is not at the left of position 23");
            Feed(account, "OR21"); Feed(account, "OR22"); Feed(account, "ORx");
            PumpUntil(() => !buffs.Visible && buffs.Slots.Count == 0, "OR empties the bar");
            buffs.SlotClicked -= onSlot;

            // ------------------------------------------------------------ retour à l'état attendu par la suite du test
            Feed(account, "OR20");
            Feed(account, "GA;103;42;-8"); Feed(account, "GA;103;42;-9"); Feed(account, "GA;999;42;GTL|42|43|-7");
            PumpUntil(() => timeline.Entries.Count == 3 && timeline.SummonedBackgrounds.Count == 0 && timeline.Width == widthBefore, "summoned fighters removed");
            Check(form.Panels.Current == card && card.FighterId == 42, "Fighter card closed before the end of the fight");
        }
        finally { LangData.Clear(); }
    }

    private static void Run()
    {
        string previous = Environment.CurrentDirectory;
        string folder = Path.Combine(TestPaths.Work, "fight-ui"); Directory.CreateDirectory(folder); Environment.CurrentDirectory = folder;
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        try
        {
            MessagesReception.Init(); Spell.AllSpells.Clear();
            var spell = new Spell(10, "Sort test 10"); spell.GetSpellsStats(1, new SpellStats { PA = 3, Min_portee = 1, Max_portee = 6 });
            Map.AllBotMaps[900094] = new Map { MapID = 900094, MapWidth = 3, MapHeight = 4, MapData = string.Concat(Enumerable.Repeat("HhGaeaaaaa", 18)) };
            using (var account = new Accounts(new AccountConfig("synthetic-fight-ui", "synthetic", "loopback")))
            {
                Task<Socket> accept = listener.AcceptSocketAsync();
                Complete(account.Connexion.ConnectToServer(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port)); Complete(accept);
                using (Socket peer = accept.Result)
                {
                    peer.ReceiveTimeout = 6000;
                    account.Game.character.SetPerso_Data(42, "Personnage de test", 25, 0, 8);
                    account.Game.Map.SetRefreshMap("900094|date|"); account.Game.character.Cell = account.Game.Map.MapCells[0];
                    account.Game.character.Spells[10] = Spell.ForCharacter(10, 1);
                    // Lot X12 (V-26) : 3 PA et 2 tours de relance, pour voiler la case faute de PA ou pendant le délai.
                    account.Game.character.Spells[10].Stats[1] = new SpellStats { PA = 3, Interval = 2, Max_portee = 1 };
                    account.AccountStates = AccountStates.CONNECTED_INACTIVE;
                    using (var form = new GameClientFullform(account))
                    {
                        form.ShowInTaskbar = false; form.Opacity = 0; form.Show(); Application.DoEvents();
                        Fights fight = account.Game.Fight;
                        TimelineControl timeline = form.Timeline; FightOptionButtons options = form.FightOptions; ChallengeMenu menu = form.PlacementMenu;
                        var giveUp = (Button)Get(form, "giveUp"); var combatTools = (Control)Get(form, "combatTools");
                        var map = (UserMapControl)Get(form.Map, "UserMap");
                        Check(timeline != null && options != null && menu != null && !timeline.Visible && !options.Visible && !menu.Visible && !combatTools.Visible,
                            "Fight controls are shown outside a fight");
                        Check(form.Panels.Get<FightResultPanel>() != null && !form.Panels.Visible, "Result panel is not registered or the drawer is open");

                        // Lot X7 : hors combat, Go accroche ses icônes à l'épée de l'équipe (onFightOption : sprite qui porte l'identifiant de
                        // l'équipe) ; StarLoco ne l'envoie qu'à la carte d'origine. Gc- retire l'épée et ses options, Gc+ recrée l'épée sans option.
                        Feed(account, "Gc+77;0|77;5;0;-1|78;6;0;-1"); Feed(account, "Go+H77");
                        PumpUntil(() => map.OptionIconsOf(77).Length > 0, "Go+H77 icon above the team sword");
                        Check(map.OptionIconsOf(77).SequenceEqual(new[] { "UI/Client/UI_FightOptionNeedHelpUp.png" }) && map.OptionIconsOf(78).Length == 0 && map.OptionIconsOf(79).Length == 0,
                            "Go+H77 outside a fight: " + string.Join(",", map.OptionIconsOf(77)) + " / " + string.Join(",", map.OptionIconsOf(78)));
                        PixelOfCell(map, 5); // DrawCells → DrawOverheads dessine les icônes au-dessus de l'épée
                        Feed(account, "Gc-77"); PumpUntil(() => map.OptionIconsOf(77).Length == 0, "Gc-77 removes the sword icons");
                        Check(fight.GetTeamOptions(77) == FightOptions.None, "Gc- kept the options of the ended fight");
                        Feed(account, "Go+A77"); Feed(account, "Gc+77;0|77;5;0;-1|78;6;0;-1");
                        PumpUntil(() => account.Game.Map.FightSwords.ContainsKey(77), "Gc+77 again");
                        Check(map.OptionIconsOf(77).Length == 0 && fight.GetTeamOptions(77) == FightOptions.None, "Gc+ kept options sent before the swords");
                        Feed(account, "Gc-77"); PumpUntil(() => !account.Game.Map.FightSwords.ContainsKey(77), "Gc-77 again");

                        // ---------------------------------------------------------------- placement : menu, options, drapeau
                        FeedFromNetwork(account, "GJK2|1|1|0|30000|0");
                        PumpUntil(() => menu.Visible && options.Visible, "placement menu and options after GJK received on the network thread");
                        // Checked on the UI thread: InvokeRequired is true when the handle was created by the network thread
                        // (the former BotUi.OnUi ran the action there for controls created hidden, without a handle).
                        Check(menu.IsHandleCreated && !menu.InvokeRequired && options.IsHandleCreated && !options.InvokeRequired,
                            "Placement menu or options got their window handle on the network thread");
                        Feed(account, "GP" + Hash.Get_Cell_Char(0) + Hash.Get_Cell_Char(3) + "|" + Hash.Get_Cell_Char(9) + "|0");
                        Feed(account, "GM|+0;1;0;42;Personnage de test;1;10^100;0|+3;1;0;43;Allié de test;1;10^100;0"); Feed(account, "GIC|42;3;1");
                        PumpUntil(() => menu.Visible && options.Visible && combatTools.Visible, "placement controls");
                        Check(fight.CanCancel && fight.HasChallengeMenu && fight.FightType == 0, "GJK fields 2, 3 and 6 were not read");
                        Check(menu.CancelButton.Visible && menu.ReadyButton.Text == "Prêt" && menu.ReadyButton.Enabled, "Placement menu does not show Prêt and Annuler");
                        Check(giveUp.Visible && giveUp.Enabled && giveUp.Text == "Abandonner", "Give-up button missing during placement");
                        Check(options.ButtonFor(FightOptions.BlockJoiner).Visible && options.ButtonFor(FightOptions.NeedHelp).Visible && options.ButtonFor(FightOptions.BlockSpectators).Visible
                            && !options.ButtonFor(FightOptions.PartyOnly).Visible && options.FlagButton.Visible && options.TacticButton.Visible && options.TacticButton.Enabled,
                            "Placement options differ from the client (fN, fH, fS, flag, tactic mode; fP hidden without party)");
                        Check(options.TooltipOf(options.ButtonFor(FightOptions.BlockJoiner)).Contains("rejoindre"), "Option tooltip missing");
                        options.ButtonFor(FightOptions.BlockJoiner).PerformClick(); Expect(peer, "fN", "Block joiner button does not send fN");
                        Check(!options.ButtonFor(FightOptions.BlockJoiner).Checked, "Option state changed before the server answered");
                        Feed(account, "Go+A42"); PumpUntil(() => options.ButtonFor(FightOptions.BlockJoiner).Checked, "Go+A42 checked");
                        Feed(account, "Go-A42"); PumpUntil(() => !options.ButtonFor(FightOptions.BlockJoiner).Checked, "Go-A42 unchecked");
                        options.ButtonFor(FightOptions.NeedHelp).PerformClick(); Expect(peer, "fH", "Help button does not send fH");
                        options.ButtonFor(FightOptions.BlockSpectators).PerformClick(); Expect(peer, "fS", "Spectators button does not send fS");
                        Feed(account, "Go+S42"); PumpUntil(() => options.ButtonFor(FightOptions.BlockSpectators).Checked, "Go+S42 checked");
                        // Lot X7 : icônes d'options au-dessus du chef de l'équipe (addSpriteOverHeadItem("FightOptions") du client), dans l'ordre A, S, P, H.
                        Check(map.OptionIconsOf(42).SequenceEqual(new[] { "UI/Client/UI_FightOptionBlockSpectatorUp.png" }) && map.OptionIconsOf(43).Length == 0,
                            "Go+S42 did not give the team leader its spectator icon: " + string.Join(",", map.OptionIconsOf(42)));
                        Check(UserMapControl.FightOptionIconFiles(FightOptions.NeedHelp | FightOptions.BlockJoiner)
                            .SequenceEqual(new[] { "UI/Client/UI_FightOptionBlockJoinerUp.png", "UI/Client/UI_FightOptionNeedHelpUp.png" })
                            && UserMapControl.FightOptionIconFiles(FightOptions.None).Length == 0, "Option icons are not in the client order (A, S, P, H)");

                        menu.ReadyButton.PerformClick(); Expect(peer, "GR1", "Placement menu Prêt does not send GR1");
                        Check(!fight.IsReady, "Ready state predicted locally");
                        Feed(account, "GR142"); PumpUntil(() => menu.ReadyButton.Text == "Annuler", "ready tick");
                        // Lot X7 : GR1 de chaque combattant → clip « prêt » (ready.swf) au-dessus du sprite, à la place de l'aura ; GR0 le retire.
                        Feed(account, "GR143"); Feed(account, "GRx"); Feed(account, "GR199");
                        PumpUntil(() => fight.IsFighterReady(42) && fight.IsFighterReady(43) && !fight.IsFighterReady(99), "GR1 per fighter");
                        // Sprites en staticR (direction 1) : le clip « prêt » ignore xtraClipTopAnimations, comme addExtraClip du client.
                        PumpUntil(() => form.Map.ExtraClips.Active.Count(clip => clip.Family == ActorExtraClips.ReadyFamily && clip.Above && !clip.TopClipRule
                            && (clip.ActorId == 42 || clip.ActorId == 43)) == 2, "ready clips of both fighters");
                        menu.ReadyButton.PerformClick(); Expect(peer, "GR0", "Second click does not send GR0");
                        Feed(account, "GR042"); PumpUntil(() => menu.ReadyButton.Text == "Prêt", "ready reset");
                        PumpUntil(() => !fight.IsFighterReady(42) && fight.IsFighterReady(43)
                            && form.Map.ExtraClips.Active.All(clip => clip.Family != ActorExtraClips.ReadyFamily || clip.ActorId == 43), "GR042 removed the clip of 42 only");

                        Feed(account, "Gf43|7"); PumpUntil(() => form.Map.DisplayedFlag != null && form.Map.DisplayedFlag.CellId == 7 && form.Map.DisplayedFlag.ActorId == 43, "Gf43|7 flag");
                        Feed(account, "Gf43"); Feed(account, "Gfx|y"); Application.DoEvents();
                        Check(form.Map.DisplayedFlag.CellId == 7, "Malformed Gf replaced the flag");
                        options.FlagButton.PerformClick(); Check(form.Map.FlagMode, "Flag button did not arm the flag mode");
                        // Lot X8 : switchToFlagSet du client, la flèche reste et la cellule survolée reçoit le pointeur « C0 » ; pas de chemin.
                        Hover(map, 5);
                        Check(map.Cursor == Cursors.Default && !map.IsAiming && map.PointerCells.Count == 1 && map.PointerCells[0].Count == 1
                            && map.PointerCells[0].Contains((short)5) && map.PathPreview.Count == 0, "Flag mode pointer is not the hovered cell alone");
                        ClickCell(map, 5); Expect(peer, "Gf5", "Click in flag mode does not send Gf<cell>");
                        Check(!form.Map.FlagMode && fight.IsPlacement && map.PointerCells.Count == 0, "Flag mode stays armed (or keeps its pointer) after the click");
                        options.FlagButton.PerformClick(); Check(form.Map.FlagMode, "Flag mode not re-armed");
                        Check(form.ProcessShortcut(Keys.Escape) && !form.Map.FlagMode, "Escape does not cancel the flag mode");
                        NoPacket(peer, "Escape in flag mode sent a packet");
                        // Lot X12 (V-26, règle du client) : avant GS, placement compris, les cases de sort sont voilées (NOT_IN_FIGHT).
                        ShortcutBar spellBar = form.Banner.Shortcuts; Button spellSlot = spellBar.SlotButtons[0];
                        spellBar.RefreshContent();
                        Check(spellBar.SpellAt(1) == 10 && !Flag(spellSlot, "Available") && !Flag(spellBar.CloseCombatSlot, "Available"), "Spell cells are not dimmed during the placement");

                        // ---------------------------------------------------------------- combat lancé : ligne de temps
                        Feed(account, "GS");
                        Feed(account, "GM|+9;1;0;-7;101;-2;1100^100;1;-1;-1;-1;0,0,0,0;60;4;2;1");
                        Feed(account, "GTM|42;0;100;8;3;3;;100|-7;0;60;4;2;9;;60|43;0;50;6;3;6;;50");
                        PumpUntil(() => !menu.Visible && !options.ButtonFor(FightOptions.BlockJoiner).Visible, "options after GS");
                        Check(!options.ButtonFor(FightOptions.NeedHelp).Visible && options.ButtonFor(FightOptions.BlockSpectators).Visible && options.FlagButton.Visible
                            && options.TacticButton.Visible && options.TacticButton.Enabled, "Running fight keeps only spectators, flag and tactic mode");
                        // Lot X33 : mode tactique purement local (Game.isTacticMode du client) ; le bouton reste enfoncé, la carte le suit.
                        options.TacticButton.PerformClick();
                        PumpUntil(() => fight.TacticMode && options.TacticButton.Checked && map.TacticView, "tactic mode on");
                        NoPacket(peer, "Tactic mode button sent a packet");
                        options.TacticButton.PerformClick();
                        PumpUntil(() => !fight.TacticMode && !options.TacticButton.Checked && !map.TacticView, "tactic mode off");
                        Check(!timeline.Visible && timeline.Entries.Count == 0, "Timeline shown before GTL");
                        FeedFromNetwork(account, "GTL|42|43|-7");
                        PumpUntil(() => timeline.Visible && timeline.Entries.Count == 3, "GTL portraits (packet received on the network thread)");
                        Check(timeline.IsHandleCreated && !timeline.InvokeRequired, "Timeline got its window handle on the network thread");
                        IReadOnlyList<TimelineEntry> entries = timeline.Entries;
                        Check(entries[0].FighterId == 42 && entries[1].FighterId == 43 && entries[2].FighterId == -7, "Timeline order differs from GTL");
                        Check(entries[0].Name == "Personnage de test" && entries[1].Name == "Allié de test" && entries[2].Life == 60 && entries[2].Team == 1,
                            "Timeline entries do not carry the fighters' data: " + string.Join(" / ", entries.Select(entry => entry.Name + " " + entry.Life + " " + entry.Team)));
                        Check(entries[0].Bounds.X < entries[1].Bounds.X && entries[1].Bounds.X < entries[2].Bounds.X && entries[1].Bounds.X - entries[0].Bounds.X == TimelineControl.ItemWidth,
                            "Portraits are not laid out at ITEM_WIDTH");
                        Check(timeline.Width >= 3 * TimelineControl.ItemWidth && timeline.Top >= 0 && timeline.Left > 0, "Timeline is not centred on top of the map");
                        Check(timeline.CurrentFighterId == 0 && timeline.HighlightedFighterId == 0 && entries.All(entry => !entry.IsCurrent && !entry.IsHighlighted), "Highlight without GTR or GTS");
                        Feed(account, "GTR43"); Expect(peer, "GT", "GTR43 not answered by GT");
                        PumpUntil(() => timeline.HighlightedFighterId == 43, "GTR highlight");
                        entries = timeline.Entries;
                        Check(entries[1].IsHighlighted && !entries[1].IsCurrent && !entries[0].IsHighlighted, "GTR did not frame the announced fighter");
                        Feed(account, "GTS43|30000");
                        PumpUntil(() => timeline.CurrentFighterId == 43, "GTS current");
                        PumpUntil(() => ((Label)Get(form, "summary")).Text.StartsWith("Tour de Allié de test"), "status bar names the fighter whose turn it is");
                        // Another fighter's turn: its own PA and PM (GTM 43 : 6 PA, 3 PM), never those of the account (8 PA).
                        Check(((Label)Get(form, "summary")).Text == "Tour de Allié de test · 6 PA · 3 PM",
                            "status bar shows other points than the current fighter's: " + ((Label)Get(form, "summary")).Text);
                        // Le tour d'un autre ne voile pas la case : le client refuse seulement le clic (NOT_YOUR_TURN n'est pas testé par la barre).
                        spellBar.RefreshContent();
                        Check(Flag(spellSlot, "Available"), "Another fighter's turn dimmed the spell cell");
                        entries = timeline.Entries;
                        Check(entries[1].IsCurrent && entries[1].IsHighlighted && timeline.RemainingMilliseconds > 20000 && timeline.RemainingMilliseconds <= 30000,
                            "GTS43|30000 (two fields) did not start the chrono");
                        Check(timeline.Describe(entries[1]).Contains("tour en cours") && timeline.Describe(entries[2]).Contains("60 PV") && timeline.Describe(entries[2]).Contains("4 PA"),
                            "Portrait tooltip lacks the turn or the points");
                        Check(timeline.EntryAt(new Point(entries[1].Bounds.X + 5, entries[1].Bounds.Y + 5)) == entries[1], "EntryAt does not find the portrait");
                        using (var image = new Bitmap(timeline.Width, timeline.Height))
                        {
                            timeline.DrawToBitmap(image, new Rectangle(0, 0, image.Width, image.Height));
                            Color frame = image.GetPixel(0, 0);
                            Check(Math.Abs(frame.R - 180) <= 16 && Math.Abs(frame.G - 172) <= 16 && Math.Abs(frame.B - 141) <= 16, "Timeline frame is not the gold rule: " + frame);
                        }
                        // ---------------------------------------------------------------- lot X7 : premier tour, zones GDZ, invisibilité GA;150
                        // Le premier tour retire l'état « prêt » (onTurnStart isFirstTurn : clips du dessus retirés de tous les sprites).
                        Check(!fight.IsFighterReady(43) && !form.Map.ExtraClips.Active.Any(clip => clip.Family == ActorExtraClips.ReadyFamily), "Ready state survived the first turn");
                        // GDZ+ : zone de la couleur ZONE_COLOR[3] fondue à 30 % (Zone.ALPHA) sur la cellule ; GDZ- l'efface.
                        Color before = PixelOfCell(map, 5);
                        Feed(account, "GDZ+5;0;3"); Feed(account, "GDZx"); Feed(account, "GDZ+a;b;c");
                        Check(fight.Zones.Count == 1 && fight.Zones[0].CellId == 5 && fight.Zones[0].Size == 0 && fight.Zones[0].Color == 3, "GDZ+5;0;3 not kept as the only zone");
                        int zoneRgb = FightZoneLayer.Rgb(3);
                        Color zoned = PixelOfCell(map, 5);
                        Func<int, int, int> blend = (under, over) => (int)Math.Round(under * (100 - FightZoneLayer.FillAlphaPercent) / 100.0 + over * FightZoneLayer.FillAlphaPercent / 100.0);
                        Check(Math.Abs(zoned.R - blend(before.R, (zoneRgb >> 16) & 0xFF)) <= 10 && Math.Abs(zoned.G - blend(before.G, (zoneRgb >> 8) & 0xFF)) <= 10
                            && Math.Abs(zoned.B - blend(before.B, zoneRgb & 0xFF)) <= 10, "GDZ zone is not blended at 30 % on its cell: " + before + " -> " + zoned + " with " + zoneRgb.ToString("X6"));
                        Feed(account, "GDZ-5;0;3");
                        Check(fight.Zones.Count == 0 && PixelOfCell(map, 5) == before, "GDZ- did not erase the zone");
                        Feed(account, "GDZ+5;1;3");
                        Check(fight.Zones.Count == 1 && FightZoneLayer.CellsOf(fight.Zones[0], account.Game.Map.MapCells).OrderBy(id => id).SequenceEqual(
                            account.Game.Map.MapCells.Where(c => c != null && c.IsActive && account.Game.Map.MapCells[5].GetDistanceBetweenCells(c) <= 1).Select(c => (int)c.CellID).OrderBy(id => id)),
                            "Zone of size 1 does not cover the cells at distance 1");
                        Feed(account, "GDZ-5;1;3"); Check(fight.Zones.Count == 0, "GDZ- of the size 1 zone ignored");
                        // GA;150 : l'autre combattant disparaît (setVisible(false)), le sien passe à 40 % (setAlpha(40)), journal dans le chat (INFO_FIGHT_CHAT).
                        PumpUntil(() => map.GetActorVisualState(43) != null && map.GetActorVisualState(43).IsVisible && map.GetActorVisualState(42) != null, "fighters drawn before GA;150");
                        Feed(account, "GA;150;43;43,2"); Feed(account, "GA;150;43;zz");
                        PumpUntil(() => fight.IsFighterInvisible(43) && !map.GetActorVisualState(43).IsVisible, "GA;150 did not hide the other fighter");
                        Check((map.GetActorVisualState(43).SpriteReason ?? string.Empty).Contains("invisible") && fight.InvisibleFighterIds.SequenceEqual(new[] { 43 }), "Hidden fighter lacks its reason or is not listed");
                        Feed(account, "GA;150;42;42,2");
                        PumpUntil(() => map.GetActorVisualState(42).IsVisible && Math.Abs(map.GetActorVisualState(42).Alpha - .4f) < .01f, "own invisible fighter is not drawn at 40 %");
                        PumpUntil(() => form.Chat.View.DisplayedLines.Any(line => line.Filter == ChatFilter.Infos && line.Text == "Allié de test devient invisible."), "journal line of GA;150 missing in the chat");
                        Feed(account, "GA;150;43;43,0"); Feed(account, "GA;150;42;42,0");
                        PumpUntil(() => !fight.IsFighterInvisible(43) && map.GetActorVisualState(43).IsVisible && map.GetActorVisualState(42).Alpha == 1f, "GA;150 with 0 turn did not show the fighters again");
                        Check(form.Chat.View.DisplayedLines.Any(line => line.Text == "Personnage de test redevient visible."), "journal line of the visibility return missing");

                        Feed(account, "GTF43"); PumpUntil(() => timeline.CurrentFighterId == 0, "GTF");
                        Check(timeline.RemainingMilliseconds == 0 && timeline.HighlightedFighterId == 43, "GTF kept the chrono or lost the GTR frame");
                        Feed(account, "GTS42|30000"); PumpUntil(() => timeline.CurrentFighterId == 42, "own turn");
                        PumpUntil(() => ((Label)Get(form, "summary")).Text == "Votre tour · 8 PA · 3 PM", "status bar shows the account's points on its turn");
                        // V-26 : PA insuffisants puis délai de relance (tours restants dans le coin, showLabel) voilent la case.
                        spellBar.RefreshContent();
                        Check(Flag(spellSlot, "Available") && Badge(spellSlot) == null, "Spell cell dimmed on the own turn");
                        Feed(account, "GTM|42;0;100;2;3;3;;100"); spellBar.RefreshContent();
                        Check(!Flag(spellSlot, "Available") && Badge(spellSlot) == null, "Spell cell is not dimmed without enough AP (NOT_ENOUGH_AP)");
                        Feed(account, "GTM|42;0;100;8;3;3;;100"); spellBar.RefreshContent(); Check(Flag(spellSlot, "Available"), "Spell cell stayed dimmed with AP back");
                        Feed(account, "GAS42"); Feed(account, "GA;300;42;10,5,,1"); Feed(account, "GAF0|42");
                        Expect(peer, "GKK0", "GAF of the spell cast not acknowledged");
                        Check(fight.GetSpellCooldownRemaining(10) == 2, "Spell cooldown not recorded: " + fight.GetSpellCooldownRemaining(10));
                        spellBar.RefreshContent();
                        Check(!Flag(spellSlot, "Available") && Badge(spellSlot) == "2" && !Flag(spellSlot, "WrongState"), "Spell cell in cooldown is not dimmed with its turns (CANT_LAUNCH_BEFORE)");

                        // ---------------------------------------------------------------- corps à corps (lot X1) : case ², clic adjacent
                        Cell origin = account.Game.character.Cell;
                        Cell near = account.Game.Map.MapCells.FirstOrDefault(c => c != null && c.IsActive && c.CellID != 6 && origin.GetDistanceBetweenCells(c) == 1);
                        Cell far = account.Game.Map.MapCells.FirstOrDefault(c => c != null && c.IsActive && c.CellID != 6 && origin.GetDistanceBetweenCells(c) == 2);
                        Check(origin.CellID == 3 && near != null && far != null, "No free cell at distance 1 and 2 of the character");
                        Feed(account, "GA;4;42;-7," + near.CellID);
                        // GM complet d'un joueur en combat (StarLoco) : l'équipe est le 25e champ.
                        Feed(account, "GM|+3;1;0;42;Personnage de test;8;80^100;0;25;0,0,0,0;-1;-1;-1;,,,,;100;8;3;0;0;0;0;0;0;0;0");
                        Check(fight.Fighters[42].Team >= 0 && fight.Fighters[-7].Team >= 0 && fight.Fighters[42].Team != fight.Fighters[-7].Team, "Teams of GM not known");
                        ShortcutBar bar = form.Banner.Shortcuts; Button slot = bar.CloseCombatSlot;
                        // Sans arme, la case montre le poing DefaultCC (clips/defaultcc.swf, 32 × 32), lu hors du fil de l'interface.
                        PumpUntil(() => { bar.RefreshContent(); return slot.GetType().GetProperty("Icon").GetValue(slot) is Image icon && icon.Width == 32 && icon.Height == 32; },
                            "DefaultCC icon of the ² slot");
                        Check(Flag(slot, "Available") && !Flag(slot, "SelectedSpell") && slot.AccessibleName.Contains("Poings")
                            && bar.CloseCombatTooltip.Contains("(²)")
                            && bar.CloseCombatTooltip.Contains("4 PA") && !bar.CloseCombatTooltip.Contains("à venir"), "Close combat slot is not active: " + bar.CloseCombatTooltip);
                        slot.PerformClick();
                        PumpUntil(() => form.Map.SelectedSpellId == Fights.CloseCombatSpellId, "² selects the close combat");
                        var targets = (HashSet<short>)Get(map, "spellTargets");
                        Check(targets != null && targets.Contains(near.CellID) && !targets.Contains(far.CellID) && !targets.Contains(origin.CellID),
                            "Close combat targets are not the adjacent cells");
                        // Lot X8 : portée du poing (1–1) en zone #246696, poing DefaultCC sur le curseur, pointeur « P » sur une cible valable,
                        // croix d'interdiction ailleurs ; ni chemin ni pointeur pendant la visée hors cible.
                        Check(map.IsAiming && map.AimIcon == "Client/DefaultCC" && map.SpellRange.Count > 0
                            && map.SpellRange.All(id => origin.GetDistanceBetweenCells(account.Game.Map.MapCells[id]) == 1), "Close combat range zone is not the adjacent ring");
                        Hover(map, near.CellID);
                        Check(!map.CursorForbidden && map.PointerCells.Count == 1 && map.PointerCells[0].Count == 1 && map.PointerCells[0].Contains(near.CellID),
                            "Pointer of the fists is not the hovered target cell");
                        Hover(map, far.CellID);
                        Check(map.CursorForbidden && map.PointerCells.Count == 0 && map.PathPreview.Count == 0, "Invalid target shows a pointer, a path or no forbidden cross");
                        bar.RefreshContent();
                        Check(Flag(slot, "SelectedSpell") && ((Label)Get(form, "summary")).Text.Contains("Corps à corps"), "Selected ² slot or status text missing");
                        ClickCell(map, far.CellID); NoPacket(peer, "Close combat on a cell at distance 2 was sent");
                        Check(form.Map.SelectedSpellId == Fights.CloseCombatSpellId && ((Label)Get(form, "summary")).Text.Contains("adjacente"),
                            "Refused target did not explain the adjacency");
                        ClickCell(map, near.CellID); Expect(peer, "GA303" + near.CellID, "Click in close combat mode does not send GA303<cell>");
                        PumpUntil(() => form.Map.SelectedSpellId == null, "close combat aim released after sending");
                        Feed(account, "GAS42"); Feed(account, "GA;300;42;0," + near.CellID + ",0,1"); Feed(account, "GA;102;42;42,-4"); Feed(account, "GAF0|42");
                        Expect(peer, "GKK0", "GAF of the fists attack not acknowledged");
                        Feed(account, "GA;102;42;42,-0"); Check(!fight.IsActionPending && fight.ActionPoints == 4, "Fists casting lock not released");
                        // Ajout du bot : clic sur l'ennemi adjacent sans sort choisi.
                        ClickCell(map, near.CellID); Expect(peer, "GA303" + near.CellID, "Click on an adjacent enemy does not attack");
                        Feed(account, "GAS42"); Feed(account, "GA;300;42;0," + near.CellID + ",0,1"); Feed(account, "GA;102;42;42,-4"); Feed(account, "GAF0|42");
                        Expect(peer, "GKK0", "GAF of the second attack not acknowledged"); Feed(account, "GA;102;42;42,-0");
                        ClickCell(map, near.CellID); NoPacket(peer, "Attack sent without action points");
                        Check(((Label)Get(form, "summary")).Text.Contains("PA insuffisants"), "Missing AP not reported: " + ((Label)Get(form, "summary")).Text);
                        bar.RefreshContent(); Check(!Flag(slot, "Available") && bar.CloseCombatTooltip.Contains("PA insuffisants"), "Slot active without AP");
                        slot.PerformClick(); Application.DoEvents();
                        Check(form.Map.SelectedSpellId == null, "² selected the close combat without AP");
                        // SH0 (touche ²), puis Échap annule la visée sans rien envoyer.
                        Feed(account, "GTM|42;0;100;8;3;3;;100");
                        Check(form.ProcessShortcut(Keys.Oem7) && form.Map.SelectedSpellId == Fights.CloseCombatSpellId, "SH0 does not select the close combat");
                        Check(form.ProcessShortcut(Keys.Escape) && form.Map.SelectedSpellId == null, "Escape does not cancel the close combat aim");
                        NoPacket(peer, "Escape in close combat mode sent a packet");
                        // Lot X8 : pendant son tour, le survol montre le chemin de combat du client (calculatePath : au plus PM cases, quatre
                        // directions, combattants évités) en formes de sélection opaques #FF6600 ; rien vers une cellule occupée.
                        Cell walk = account.Game.Map.MapCells.FirstOrDefault(c => c != null && c.IsWalkable() && origin.GetDistanceBetweenCells(c) == 2
                            && !fight.Fighters.Values.Any(f => !f.IsDead && f.CellId == c.CellID) && fight.PreviewMovePath(c.CellID) != null);
                        Check(walk != null, "No free cell at distance 2 reachable in combat");
                        var expectedPath = new HashSet<short>(fight.PreviewMovePath(walk.CellID).Skip(1).Select(c => c.CellID));
                        Check(expectedPath.Count == 2 && expectedPath.Contains(walk.CellID), "Combat path preview is not two steps long");
                        // Comme le client, le chemin se calcule au survol d'une nouvelle cellule : passer d'abord sur la cellule du personnage.
                        Hover(map, origin.CellID); PumpUntil(() => map.PathPreview.Count == 0, "no combat path on the own cell");
                        Hover(map, walk.CellID);
                        PumpUntil(() => map.PathPreviewUsesSelection && new HashSet<short>(map.PathPreview).SetEquals(expectedPath), "combat path preview on hover");
                        Color path = PixelOfCell(map, walk.CellID);
                        Check(path.R > 225 && path.G > 80 && path.G < 125 && path.B < 45, "Combat path cell is not the opaque CELL_PATH_OVER_COLOR: " + path);
                        Hover(map, near.CellID); PumpUntil(() => map.PathPreview.Count == 0, "no combat path towards an occupied cell");
                        Hover(map, walk.CellID); PumpUntil(() => map.PathPreview.Count == 2, "combat path back on a free cell");
                        Feed(account, "GTF42"); PumpUntil(() => map.PathPreview.Count == 0, "combat path kept after the end of the turn");
                        Feed(account, "GTS42|30000"); PumpUntil(() => fight.IsMyTurn, "own turn again");
                        // ---------------------------------------------------------------- lot X10 : invoqués, fiche du combattant, envoûtements
                        SummonsEffectsAndBuffs(form, account, peer, fight, timeline, map, near);
                        Feed(account, "GA;103;42;-7"); PumpUntil(() => timeline.Entries.Count == 2, "dead fighter removed");
                        Feed(account, "GTL|x"); Feed(account, "GTL|42|zz"); Application.DoEvents();
                        Check(timeline.Entries.Count == 2 && timeline.Visible, "Malformed GTL changed the timeline");

                        // ---------------------------------------------------------------- abandon : boîte puis GQ
                        giveUp.PerformClick(); PumpUntil(() => BotDialogs.OpenDialogs.Count == 1, "give-up dialog");
                        Form ask = BotDialogs.OpenDialogs[0];
                        Check(All(ask).OfType<Label>().Any(label => label.Text.Contains("abandonner") && label.Text.Contains("mort")), "Give-up question lacks the client text or the death warning");
                        Answer(ask, "Non"); PumpUntil(() => BotDialogs.OpenDialogs.Count == 0, "dialog closed");
                        NoPacket(peer, "GQ sent after answering Non");
                        Check(fight.IsInFight, "Fight state changed locally after Non");
                        giveUp.PerformClick(); PumpUntil(() => BotDialogs.OpenDialogs.Count == 1, "second give-up dialog");
                        Answer(BotDialogs.OpenDialogs[0], "Oui"); Expect(peer, "GQ", "Give-up confirmation does not send GQ");
                        Check(fight.IsInFight, "Fight ended locally before GV");
                        Feed(account, "GV"); Expect(peer, "GC1", "GV is not answered by GC1");
                        PumpUntil(() => !combatTools.Visible && !timeline.Visible && !options.Visible && !fight.IsInFight, "GV hides the fight controls");
                        Check(!(form.Panels.Current is FightResultPanel), "Result panel opened on GV");
                        // Lot X10 : la fiche du combattant se ferme avec le combat (unloadUIComponent("PlayerInfos") de Game.onLeave).
                        PumpUntil(() => !form.Panels.IsOpen(form.Panels.Get<FighterInfoPanel>()) && form.Panels.Get<FighterInfoPanel>().FighterId == 0, "fighter card closed with the fight");
                        Check(!form.Panels.Get<FighterInfoPanel>().ShowFighter(42) && form.Map.EffectsFighterId == null, "Fighter card opens outside a fight");

                        // ---------------------------------------------------------------- résultat PvM : GE avec bonus d'étoiles
                        Feed(account, "GJK2|0|1|0|30000|4"); Feed(account, "GIC|42;3;1");
                        PumpUntil(() => menu.Visible, "second placement");
                        Check(!menu.CancelButton.Visible && menu.Width < 200, "Cancel button shown although the second GJK field is 0");
                        Feed(account, "GS"); Feed(account, "GTS42|30000"); Feed(account, "GTF42"); Feed(account, "GTS42|30000"); Feed(account, "GTF42");
                        // ---------------------------------------------------------------- défis (lot X9) : colonne, détail, Gdi, chat
                        ChallengePanel challenges = form.Challenges;
                        Check(challenges != null && !challenges.Visible && challenges.Icons.Count == 0, "Challenge column shown before Gd");
                        string challengeLang = Path.Combine(TestPaths.Work, "x9-ui-lang"); Directory.CreateDirectory(challengeLang);
                        foreach (string old in Directory.GetFiles(challengeLang, "*.xml")) File.Delete(old);
                        File.WriteAllText(Path.Combine(challengeLang, "fightChallenge.xml"), "<?xml version='1.0' encoding='utf-8'?>\n"
                            + "<BotLang famille=\"fightChallenge\" langue=\"fr\" version=\"1\" source=\"fightChallenge_fr_1.swf\">\n"
                            + "<entree table=\"FC\" id=\"3\" d=\"Abattre %1 en premier (texte de test).\" g=\"4\" n=\"Volontaire de test\" />\n"
                            + "<entree table=\"FC\" id=\"17\" d=\"Ne perdre aucun point de vie (texte de test).\" g=\"17\" n=\"Intact de test\" />\n</BotLang>\n",
                            new UTF8Encoding(false));
                        Check(LangData.Load(challengeLang) == 1, "Synthetic fightChallenge.xml not loaded: " + string.Join(" / ", LangData.LoadWarnings));
                        Feed(account, "GM|+9;1;0;-7;101;-2;1100^100;1;-1;-1;-1;0,0,0,0;60;4;2;1");
                        // Le GM de combat ne porte que le grade : niveau posé ici comme s'il venait de monsters.xml.
                        ((Tool_BotProtocol.Game.Monstres.Monstres)account.Game.Map.GetActor(-7)).Level = 4;
                        string monsterName = fight.Fighters[-7].Name;
                        FeedFromNetwork(account, "Gd3;1;-7;20;0;15;0"); FeedFromNetwork(account, "Gd17;0;;10;0;5;0");
                        PumpUntil(() => challenges.Visible && challenges.Icons.Count == 2 && challenges.Icons.All(icon => icon.HasIcon),
                            "challenge column with the exported client icons (Challenges/4.png, Challenges/17.png) after Gd");
                        Check(challenges.IsHandleCreated && !challenges.InvokeRequired, "Challenge column got its handle on the network thread");
                        ChallengeIcon first = challenges.Icons[0], second = challenges.Icons[1];
                        Check(challenges.Location == new Point(6, 92) && first.Size == new Size(ChallengeIcon.ColumnSize, ChallengeIcon.ColumnSize) && first.Top == ChallengePanel.IconTop
                            && second.Top - first.Top == 44 && challenges.Height >= second.Bottom && first.Challenge.Id == 3 && second.Challenge.Id == 17,
                            "Challenge column layout differs from UI_FightChallenge (38 x 38, (6 + height) x rank)");
                        string firstTip = challenges.TooltipOf(first);
                        Check(firstTip == "Volontaire de test\nAbattre " + monsterName + " (Niv. 4) en premier (texte de test).\nButin : +15%\nXP : +20%\nEtat : Challenge en cours",
                            "Challenge icon tooltip: " + firstTip);
                        Check(challenges.TooltipOf(challenges.ToggleButton) == "Affiche/Cache le groupe", "Toggle tooltip is not PARTY_OPEN_CLOSE");
                        // Clic sur l'icône → détail à droite de la colonne ; « voir la cible » → Gdi3 puis fermeture, comme FightChallengeViewer.
                        Click(first); PumpUntil(() => challenges.ViewerOpen, "challenge viewer after a click on the icon");
                        ChallengeViewer viewer = challenges.Viewer;
                        Check(viewer.Parent == challenges.Parent && viewer.Left == challenges.Right + 4 && viewer.Top == challenges.Top, "Challenge viewer is not beside the column");
                        Check(viewer.TitleText == "Challenge en cours" && viewer.NameText == "Volontaire de test" && viewer.DescriptionText.Contains(monsterName + " (Niv. 4)")
                            && viewer.DropText == "+15%" && viewer.XpText == "+20%" && viewer.StateText == "Etat : Challenge en cours" && viewer.ViewButton.Visible,
                            "Challenge viewer texts: " + viewer.NameText + " / " + viewer.DescriptionText + " / " + viewer.StateText);
                        Check(viewer.TooltipOf(viewer.Controls["challenge-viewer-xp"]) == "Bonus de base : 20%\nBonus de groupe : 0%", "Bonus tooltip of the viewer");
                        DateTime asked = DateTime.UtcNow;
                        viewer.ViewButton.PerformClick(); Expect(peer, "Gdi3", "« Voir la cible » does not send Gdi<type>");
                        PumpUntil(() => !challenges.ViewerOpen, "viewer closed after the target request");
                        Click(first); PumpUntil(() => challenges.ViewerOpen, "viewer opened again");
                        // _lastShowAsk : une seule demande par seconde (une machine lente qui dépasse la seconde reçoit la seconde demande).
                        bool quick = (DateTime.UtcNow - asked).TotalMilliseconds < Fights.ChallengeTargetDelayMilliseconds - 100;
                        viewer.ViewButton.PerformClick();
                        if (quick) { NoPacket(peer, "Second Gdi sent within one second"); Check(challenges.ViewerOpen, "Throttled click closed the viewer"); }
                        else Expect(peer, "Gdi3", "Gdi not sent again after one second");
                        // Le serveur répond par Gf<cible>|<cellule>, dessiné en drapeau.
                        Feed(account, "Gf-7|5"); PumpUntil(() => form.Map.DisplayedFlag != null && form.Map.DisplayedFlag.ActorId == -7 && form.Map.DisplayedFlag.CellId == 5, "Gf answer drawn as a flag");
                        Click(second); PumpUntil(() => challenges.ViewerOpen && viewer.NameText == "Intact de test", "viewer of the second challenge");
                        Check(!viewer.ViewButton.Visible && viewer.DescriptionText == "Ne perdre aucun point de vie (texte de test).", "Viewer of a challenge without target");
                        viewer.CloseButton.PerformClick(); PumpUntil(() => !challenges.ViewerOpen, "viewer closed by its button");
                        // Bouton affiche / cache (_btnOpenClose).
                        Click(challenges.ToggleButton);
                        Check(challenges.Collapsed && !first.Visible && !second.Visible && challenges.Height == ChallengePanel.IconTop, "Toggle does not hide the icons");
                        Click(challenges.ToggleButton);
                        Check(!challenges.Collapsed && first.Visible && second.Visible && challenges.Height >= second.Bottom, "Toggle does not show the icons again");
                        // GdOK / GdKO : symboles ChallengeOK / ChallengeKO sur les icônes et lignes du chat (INFO_CHAT).
                        FeedFromNetwork(account, "GdOK3"); FeedFromNetwork(account, "GdKO17");
                        PumpUntil(() => form.Chat.View.DisplayedLines.Any(line => line.Text.Contains("Challenge réussi : Volontaire de test"))
                            && form.Chat.View.DisplayedLines.Any(line => line.Text.Contains("Challenge raté : Intact de test")), "challenge lines in the chat");
                        PumpUntil(() => first.HasStateMark && second.HasStateMark && first.Challenge.State == FightChallengeState.Succeeded
                            && second.Challenge.State == FightChallengeState.Failed, "ChallengeOK / ChallengeKO marks on the icons");
                        Check(challenges.TooltipOf(first).EndsWith("Etat : Challenge réussi") && challenges.TooltipOf(second).EndsWith("Etat : Challenge raté"), "Tooltip state after GdOK/GdKO");
                        // Drapeau armé quand le combat se termine : le mode est désarmé, le clic suivant n'est pas avalé.
                        PumpUntil(() => options.FlagButton.Visible && options.FlagButton.Enabled, "flag button after GS");
                        options.FlagButton.PerformClick(); Check(form.Map.FlagMode, "Flag mode not armed before GE");
                        Feed(account, "GE120000;15|42|0|2;42;Personnage de test;25;0;100;150;200;320;0;0;311~2,312~1;40|0;-7;101;4;1;;;;;;;;|zz;1");
                        Expect(peer, "GC1", "GE is not followed by GC1");
                        PumpUntil(() => form.Panels.Current is FightResultPanel, "result panel");
                        var result = (FightResultPanel)form.Panels.Current;
                        Check(result.Result != null && result.Result.StarBonus == 15 && result.Result.Rejected.Count == 1, "Result not handed to the panel");
                        Check(result.HeadingText.Contains("Résultat du combat") && result.HeadingText.EndsWith(" : 2"), "Heading lacks the turn count: " + result.HeadingText);
                        Check(result.DurationText.Contains("2 min 00 s") && result.BonusText.Contains("15"), "Duration or star bonus differs: " + result.DurationText + " / " + result.BonusText);
                        Check(result.Winners.Items.Count == 1 && result.Losers.Items.Count == 1 && !result.Collectors.Visible, "Winners / losers rows differ");
                        ListViewItem winner = result.Winners.Items[0], loser = result.Losers.Items[0];
                        Check(result.Winners.Columns.Count == 7 && result.Winners.Columns[6].Text == "Objets gagnés", "PvM columns differ from GameResultTeam");
                        Check(winner.Text == "Personnage de test" && winner.Cell(1) == "25" && winner.Cell(2) == "40" && winner.Cell(3) == "320" && winner.Cell(4) == "" && winner.Cell(6) == "objet #311 ×2, objet #312",
                            "Winner row differs: " + string.Join("|", winner.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(cell => cell.Text)));
                        Check(loser.Text.EndsWith("Monstre #101") && ((FightResultEntry)loser.Tag).IsDead && loser.Cell(1) == "4", "Loser row differs: " + loser.Text);
                        Check(!combatTools.Visible && !fight.IsInFight, "Fight controls stay after GE");
                        // Lot X9 : « Bonus de challenges : » et les icônes 17 x 17 du résultat ; la colonne du combat disparaît.
                        Check(result.ChallengesText == "Bonus de challenges : Volontaire de test (Challenge réussi) : XP +20%, Butin +15% · Intact de test (Challenge raté) : XP +10%, Butin +5%",
                            "Challenge bonus of the result: " + result.ChallengesText);
                        PumpUntil(() => result.ChallengeIcons.Count == 2 && result.ChallengeIcons.All(icon => icon.HasIcon && icon.HasStateMark), "result challenge icons");
                        Check(result.ChallengeIcons[0].Size == new Size(ChallengeIcon.ResultSize, ChallengeIcon.ResultSize)
                            && result.TooltipOf(result.ChallengeIcons[1]).StartsWith("Intact de test\n"), "Result challenge icon size or tooltip");
                        PumpUntil(() => !challenges.Visible && challenges.Icons.Count == 0 && !challenges.ViewerOpen, "challenge column hidden after GE");
                        LangData.Clear();
                        PumpUntil(() => !form.Map.FlagMode, "flag mode disarmed after GE");
                        Check(map.Cursor == Cursors.Default, "Flag cursor stays after the end of the fight");
                        ((Button)result.CloseButton).PerformClick(); PumpUntil(() => !form.Panels.IsOpen(result), "result closed");

                        // ---------------------------------------------------------------- résultat PvP : colonnes d'honneur
                        Feed(account, "GJK2|0|1|0|30000|1"); Feed(account, "GS");
                        Feed(account, "GE5000|42|1|2;42;Personnage de test;25;0;0;120;500;20;3;0;0;;10;100;150;200;80|0;43;Allié de test;30;1;0;50;500;-20;2;5;5;;0;0;0;0;0");
                        Expect(peer, "GC1", "PvP GE is not followed by GC1");
                        PumpUntil(() => form.Panels.Current is FightResultPanel, "pvp result panel");
                        result = (FightResultPanel)form.Panels.Current; winner = result.Winners.Items[0]; loser = result.Losers.Items[0];
                        Check(result.Winners.Columns.Count == 8 && result.Winners.Columns[3].Text == "Points d'honneur" && result.Winners.Columns[6].Text == "Points de déshonneur",
                            "PvP columns differ from GameResultTeamPVP");
                        Check(winner.Cell(2) == "10" && winner.Cell(3) == "+20 (120)" && winner.Cell(4) == "3" && winner.Cell(7) == "80", "PvP winner row differs: " + winner.Cell(3));
                        Check(loser.Cell(3) == "-20 (50)" && loser.Cell(6) == "+5 (5)" && result.HeadingText.EndsWith("Résultat du combat") && result.BonusText == "",
                            "PvP loser row or heading differs: " + loser.Cell(3) + " / " + result.HeadingText);
                        Check(result.ChallengesText == "" && result.ChallengeIcons.Count == 0, "PvP result shows the challenges of the previous fight");
                        ((Button)result.CloseButton).PerformClick(); PumpUntil(() => !form.Panels.IsOpen(result), "pvp result closed");

                        // ---------------------------------------------------------------- spectateur : GQ sans question
                        Feed(account, "GJK3|0|1|1|30000|4");
                        PumpUntil(() => combatTools.Visible && giveUp.Text == "Quitter", "spectator button");
                        // Lot X33 : le spectateur ne garde que le mode tactique (initData du client), ni drapeau ni option d'équipe.
                        PumpUntil(() => options.Visible && options.TacticButton.Visible, "spectator tactic button");
                        Check(options.Buttons.Count(button => button.Visible) == 1 && !options.FlagButton.Visible
                            && !menu.Visible && !((Control)Get(form, "ready")).Visible && !((Control)Get(form, "passTurn")).Visible, "Spectator sees fighter controls");
                        giveUp.PerformClick(); Expect(peer, "GQ", "Spectator leave does not send GQ");
                        Check(BotDialogs.OpenDialogs.Count == 0, "Spectator leave asked a confirmation");
                        Feed(account, "GV"); Expect(peer, "GC1", "Spectator GV is not answered by GC1"); PumpUntil(() => !combatTools.Visible, "spectator GV");

                        // ---------------------------------------------------------------- GE illisible : fin sans volet
                        Feed(account, "GJK2|0|1|0|30000|0"); Feed(account, "GS"); Feed(account, "GEabc|1|0"); Application.DoEvents();
                        Expect(peer, "GC1", "Unreadable GE is not followed by GC1");
                        Check(!fight.IsInFight && !(form.Panels.Current is FightResultPanel), "Unreadable GE opened the result panel or kept the fight");
                        form.Close();
                        Check(BotDialogs.OpenDialogs.Count == 0, "Dialogs stayed open after the window closed");
                    }
                }
            }
        }
        finally { listener.Stop(); Environment.CurrentDirectory = previous; LangData.Clear(); }
    }
}
