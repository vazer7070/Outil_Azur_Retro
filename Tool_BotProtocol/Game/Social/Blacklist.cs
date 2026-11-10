using System;
using System.Collections.Generic;
using System.Linq;
using Tool_BotProtocol.Game.Actions;
using Tool_BotProtocol.Game.Chat;

namespace Tool_BotProtocol.Game.Social
{
    /// <summary>
    /// Un joueur ignoré : son nom et, quand il a été ignoré depuis son sprite, son apparence (<c>nClass</c> de
    /// <c>ChatManager.addToBlacklist(nom, gfxID)</c> : la petite illustration de l'onglet « Ignorés »). Immuable.
    /// </summary>
    public sealed class BlacklistEntry
    {
        internal BlacklistEntry(string name, int? gfx) { Name = name; Gfx = gfx; }
        public string Name { get; }
        /// <summary>Apparence (classe × 10 + sexe) du sprite au moment où le joueur a été ignoré, sinon <c>null</c>.</summary>
        public int? Gfx { get; }
    }

    /// <summary>
    /// Liste noire du compte, la seule du bot comme <c>ChatManager._aBlacklist</c> est la seule du client 1.34 : les défis
    /// (<c>GA;900</c>), les invitations de groupe (<c>PIK</c>) et de guilde (<c>gJr</c>), les demandes d'échange (<c>ERK</c>) et
    /// les messages d'un joueur ignoré sont refusés ou cachés, et un message privé vers lui n'est pas envoyé
    /// (<c>CANT_WISP_BLACKLISTED</c>). Rien n'est envoyé au serveur : la liste est locale. Le client la crée au lancement et ne
    /// la vide jamais (« pour la session » : jusqu'à sa fermeture) ; le bot la garde de même tant que le compte reste ouvert,
    /// déconnexion et reconnexion comprises. Les noms se comparent sans la casse (<c>isBlacklisted</c>) ; son propre
    /// personnage n'y entre jamais. Sûre entre le fil réseau et celui de l'interface ; <see cref="Changed"/> est levé sur le
    /// fil de l'appelant.
    /// </summary>
    public sealed class Blacklist
    {
        private const string Reference = "IGNORÉS";
        private readonly object sync = new object();
        private readonly List<BlacklistEntry> entries = new List<BlacklistEntry>();
        private readonly Accounts.Accounts account;

        internal Blacklist(Accounts.Accounts account) { this.account = account; }

        /// <summary>Liste noire du compte, ou <c>null</c> hors session.</summary>
        public static Blacklist Of(Accounts.Accounts account) => account?.Game?.Interactions?.Blacklist;

        /// <summary>La liste a changé (ajout, retrait, vidage).</summary>
        public event Action Changed;

        /// <summary>Joueurs ignorés, dans l'ordre d'ajout (copie).</summary>
        public IReadOnlyList<BlacklistEntry> Entries { get { lock (sync) return entries.ToArray(); } }
        public IReadOnlyCollection<string> Names { get { lock (sync) return entries.Select(entry => entry.Name).ToArray(); } }
        public int Count { get { lock (sync) return entries.Count; } }

        /// <summary><c>ChatManager.isBlacklisted</c> : comparaison sans la casse.</summary>
        public bool Contains(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            lock (sync) return IndexOf(name) >= 0;
        }

        /// <summary>
        /// <c>ChatManager.addToBlacklist(nom, gfx)</c>, sans message : champ « Ajouter » de l'onglet « Ignorés ». Faux si le nom
        /// est vide, est celui du personnage du compte ou figure déjà dans la liste.
        /// </summary>
        public bool Add(string name, int? gfx = null)
        {
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0 || IsSelf(name)) return false;
            lock (sync)
            {
                if (IndexOf(name) >= 0) return false;
                entries.Add(new BlacklistEntry(name, gfx));
            }
            RaiseChanged();
            return true;
        }

        /// <summary>
        /// « Ignorer pour la session » d'un menu et bouton « Ignorer » d'une boîte du client : <see cref="Add"/> puis la ligne
        /// <c>TEMPORARY_BLACKLISTED</c> du chat, que le client écrit même quand le joueur était déjà ignoré. Renvoie ce texte,
        /// ou <c>null</c> si le nom est refusé (vide, ou son propre personnage).
        /// </summary>
        public string Ignore(string name, int? gfx = null)
        {
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0 || IsSelf(name)) return null;
            Add(name, gfx);
            string text = TemporaryIgnored(name);
            Say(text);
            return text;
        }

        /// <summary>
        /// <c>ChatManager.removeToBlacklist</c> : retire le joueur (le nom peut être précédé de « * », comme la cible du bouton
        /// de retrait de la fenêtre du client) et écrit <c>TEMPORARY_NOMORE_BLACKLISTED</c> dans le chat. Faux s'il n'y était pas.
        /// </summary>
        public bool Remove(string name)
        {
            name = (name ?? string.Empty).Trim();
            if (name.Length == 0) return false;
            string removed = null;
            lock (sync)
            {
                int index = IndexOf(name);
                if (index < 0 && name[0] == '*') index = IndexOf(name.Substring(1));
                if (index >= 0) { removed = entries[index].Name; entries.RemoveAt(index); }
            }
            if (removed == null) return false;
            Say(NoMoreIgnored(removed));
            RaiseChanged();
            return true;
        }

        /// <summary>Vide la liste sans message. Rien ne l'appelle pendant une session : le client ne vide jamais la sienne.</summary>
        public void Clear()
        {
            bool changed;
            lock (sync) { changed = entries.Count > 0; entries.Clear(); }
            if (changed) RaiseChanged();
        }

        public static string TemporaryIgnored(string name) => MapActionTexts.TemporaryIgnored(name);
        public static string NoMoreIgnored(string name) => MapActionTexts.Get("TEMPORARY_NOMORE_BLACKLISTED", "%1 n'est plus ignoré(e).", name);
        /// <summary>Refus d'un message privé vers un joueur ignoré (<c>Chat.send</c> du client).</summary>
        public static string CannotWhisper => MapActionTexts.Get("CANT_WISP_BLACKLISTED", "Impossible d'envoyer un message à une personne ignorée.");
        /// <summary>« Ignoré(e) » : deuxième ligne du menu d'un joueur ignoré, entre parenthèses.</summary>
        public static string IgnoredWord => MapActionTexts.Get("IGNORED_WORD", "Ignoré(e)");
        public static string IgnoreForSession => MapActionTexts.Get("BLACKLIST_TEMPORARLY", "Ignorer pour la session");
        public static string StopIgnoring => MapActionTexts.Get("BLACKLIST_REMOVE", "Ne plus ignorer ce joueur");

        private int IndexOf(string name) => entries.FindIndex(entry => string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase));

        /// <summary><c>p1 == Player.Name</c> : comparaison exacte, comme le client.</summary>
        private bool IsSelf(string name)
        {
            string self = account?.Game?.character?.Name;
            return !string.IsNullOrEmpty(self) && string.Equals(self, name, StringComparison.Ordinal);
        }

        /// <summary>Ligne <c>INFO_CHAT</c> du chat ; le journal du compte la garde aussi.</summary>
        private void Say(string text)
        {
            try
            {
                account?.Logger?.LogInfo(Reference, text);
                account?.Game?.Chat?.AddLocal(ChatMessageKind.Info, text);
            }
            catch (Exception error) when (!(error is OutOfMemoryException)) { account?.Logger?.LogException(Reference, error); }
        }

        private void RaiseChanged()
        {
            try { Changed?.Invoke(); }
            catch (Exception error) when (!(error is OutOfMemoryException)) { account?.Logger?.LogException(Reference, error); }
        }
    }
}
