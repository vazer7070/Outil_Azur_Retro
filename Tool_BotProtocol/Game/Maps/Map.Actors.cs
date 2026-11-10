using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Tool_BotProtocol.Game.Maps.Entities;
using Tool_BotProtocol.Game.Maps.Enums;
using Tool_BotProtocol.Game.Maps.Interfaces;
using Tool_BotProtocol.Utils.Crypto;

namespace Tool_BotProtocol.Game.Maps
{
    /// <summary>
    /// Acteurs et objets dynamiques de la carte, alimentés par <c>GM</c>, <c>Gc</c>, <c>GDO</c>, <c>GDC</c>, <c>GDF</c>, <c>eD</c> et <c>Oa</c>.
    /// Les événements sont levés sur le fil réseau, après la mise à jour de l'état : l'interface doit les remettre sur son fil.
    /// </summary>
    public partial class Map
    {
        private ConcurrentDictionary<long, Entites> actors;
        // Alloués à la première écriture : les milliers de cartes de BotMaps n'en ont jamais besoin.
        private ConcurrentDictionary<int, CellSnapshot> originalCells;
        // Dix caractères effectifs des cellules modifiées par GDC (champs du masque remplacés) ; les autres gardent MapData.
        private ConcurrentDictionary<int, string> cellData;
        /// <summary>
        /// Champs de <c>MapHandler.updateCell</c> du client 1.34 : bit du masque hexadécimal de <c>GDC</c>, caractère (0 à 9) et bits
        /// de ce caractère que le champ occupe dans les dix caractères d'une cellule (<c>Cell.decompress</c>) : 8192 active,
        /// 4096 ligne de vue, 2048 déplacement, 1024 niveau, 512 pente, 256 sol, 128 sol retourné, 64 rotation du sol,
        /// 32 objet 1, 16 objet 1 retourné, 8 rotation de l'objet 1, 4 objet 2, 2 objet 2 retourné, 1 objet 2 interactif.
        /// </summary>
        private static readonly int[,] CellFieldBits =
        {
            { 8192, 0, 32 }, { 4096, 0, 1 }, { 2048, 2, 56 }, { 1024, 1, 15 }, { 512, 4, 60 },
            { 256, 0, 24 }, { 256, 2, 7 }, { 256, 3, 63 }, { 128, 4, 2 }, { 64, 1, 48 },
            { 32, 0, 4 }, { 32, 4, 1 }, { 32, 5, 63 }, { 32, 6, 63 }, { 16, 7, 8 }, { 8, 7, 48 },
            { 4, 0, 2 }, { 4, 7, 1 }, { 4, 8, 63 }, { 4, 9, 63 }, { 2, 7, 4 }, { 1, 7, 2 }
        };
        private ConcurrentDictionary<long, FightSwordsActor> fightSwords;
        private ConcurrentDictionary<int, GroundObject> groundObjects;
        private ConcurrentDictionary<int, InteractiveObjectState> objectStates;

        /// <summary>Acteurs de la carte par identifiant de sprite, sans le personnage du compte (voir <see cref="Self"/>).</summary>
        public ConcurrentDictionary<long, Entites> Actors => actors;
        /// <summary>Nom historique de <see cref="Actors"/> (même dictionnaire).</summary>
        public ConcurrentDictionary<long, Entites> Entites => actors;
        /// <summary>Dernière entrée <c>GM</c> du personnage du compte (couleurs, titre, alignement…) ; null avant le premier <c>GM</c>.</summary>
        public MapActor Self { get; private set; }
        /// <summary>Épées des combats en cours sur la carte, par identifiant de combat (<c>Gc+</c> / <c>Gc-</c>).</summary>
        public ConcurrentDictionary<long, FightSwordsActor> FightSwords => LazyInitializer.EnsureInitialized(ref fightSwords);
        /// <summary>Objets posés au sol par cellule (<c>GDO+</c> / <c>GDO-</c>).</summary>
        public ConcurrentDictionary<int, GroundObject> GroundObjects => LazyInitializer.EnsureInitialized(ref groundObjects);
        /// <summary>Dernier état reçu dans <c>GDF</c> pour chaque cellule d'objet interactif.</summary>
        public ConcurrentDictionary<int, InteractiveObjectState> ObjectStates => LazyInitializer.EnsureInitialized(ref objectStates);

        public event Action<MapActor> ActorAdded;
        public event Action<MapActor> ActorRemoved;
        /// <summary>Acteur remplacé (<c>GM|~</c>, nouvel ajout du même identifiant) ou modifié (<c>eD</c>, <c>Oa</c>, fin de chemin).</summary>
        public event Action<MapActor> ActorUpdated;
        /// <summary>Tous les acteurs ont été retirés (changement de carte, <c>GA;2</c>).</summary>
        public event Action ActorsCleared;
        public event Action<int> CellUpdated;
        public event Action<int> GroundObjectChanged;
        public event Action<int> ObjectStateChanged;
        /// <summary><c>GA;2</c> du personnage : la carte va changer ; l'argument est la cinématique annoncée (vide sinon).</summary>
        public event Action<string> MapChanging;

        private void InitActors()
        {
            actors = new ConcurrentDictionary<long, Entites>();
        }

        public IEnumerable<MapActor> AllActors => actors?.Values.OfType<MapActor>() ?? Enumerable.Empty<MapActor>();
        public IReadOnlyList<T> ActorsOf<T>() where T : MapActor => AllActors.OfType<T>().ToList();
        public IReadOnlyList<MapActor> ActorsOfKind(ActorKind kind) => AllActors.Where(actor => actor.Kind == kind).ToList();
        public IReadOnlyList<PlayerActor> Players => ActorsOf<PlayerActor>();
        public IReadOnlyList<NpcActor> Npcs => ActorsOf<NpcActor>();
        public IReadOnlyList<MonsterGroupActor> MonsterGroups => ActorsOf<MonsterGroupActor>();
        public IReadOnlyList<MapActor> ActorsOnCell(int cellId) => AllActors.Where(actor => actor.CellId == cellId).ToList();

        /// <summary>Acteur par identifiant, y compris le personnage du compte.</summary>
        public MapActor GetActor(long id)
        {
            MapActor self = Self;
            if (self != null && self.Id == id) return self;
            return actors != null && actors.TryGetValue(id, out Entites entity) ? entity as MapActor : null;
        }

        /// <summary>Ajoute ou remplace un acteur ; lève <see cref="ActorAdded"/> ou <see cref="ActorUpdated"/>.</summary>
        public void AddActor(MapActor actor)
        {
            if (actor == null) return;
            if (PutActor(actor)) NotifyActorUpdated(actor); else NotifyActorAdded(actor);
        }

        public bool RemoveActor(long id)
        {
            MapActor removed = TakeActor(id, out bool found);
            if (removed != null) NotifyActorRemoved(removed);
            return found;
        }

        /// <summary>Range l'acteur sans lever d'événement ; vrai s'il en remplace un autre.</summary>
        internal bool PutActor(MapActor actor)
        {
            if (actor == null || actors == null) return false;
            bool replaced = false;
            actors.AddOrUpdate(actor.Id, actor, (key, previous) => { replaced = true; return actor; });
            return replaced;
        }

        /// <summary>Retire l'acteur sans lever d'événement.</summary>
        internal MapActor TakeActor(long id, out bool found)
        {
            Entites removed = null;
            found = actors != null && actors.TryRemove(id, out removed);
            return removed as MapActor;
        }

        internal void SetSelf(MapActor actor) => Self = actor;

        internal void ClearSelf() => Self = null;

        internal void NotifyActorAdded(MapActor actor)
        {
            if (actor != null) ActorAdded?.Invoke(actor);
        }

        internal void NotifyActorRemoved(MapActor actor)
        {
            if (actor != null) ActorRemoved?.Invoke(actor);
        }

        internal void NotifyActorUpdated(MapActor actor)
        {
            if (actor != null) ActorUpdated?.Invoke(actor);
        }

        internal void NotifyMapChanging(string cinematic) => MapChanging?.Invoke(cinematic ?? string.Empty);

        public void AddFightSwords(FightSwordsActor swords)
        {
            if (swords == null) return;
            foreach (FightTeamFlag team in swords.Teams) team.Cell = GetCellFromId((short)Math.Max(-1, Math.Min(short.MaxValue, team.CellId)));
            swords.Cell = swords.Teams.Select(team => team.Cell).FirstOrDefault(cell => cell != null);
            if (swords.Cell == null && swords.Teams.Count > 0) swords.CellId = swords.Teams[0].CellId;
            bool replaced = false;
            FightSwords.AddOrUpdate(swords.Id, swords, (key, previous) => { replaced = true; return swords; });
            if (replaced) ActorUpdated?.Invoke(swords); else ActorAdded?.Invoke(swords);
        }

        /// <summary>
        /// Applique un <c>Gt</c> (<see cref="GmParser.TryParseTeam"/>) : combattants ajoutés ou retirés de l'équipe
        /// <paramref name="teamId"/> d'un combat de la carte, puis <see cref="ActorUpdated"/> pour ses épées si quelque chose a
        /// changé. Faux si aucune épée de la carte ne porte cette équipe (le client ignore alors le paquet).
        /// </summary>
        public bool ApplyFightTeam(long teamId, IEnumerable<GmParser.TeamChange> changes)
        {
            if (fightSwords == null) return false;
            FightSwordsActor swords = null; FightTeamFlag team = null;
            foreach (FightSwordsActor candidate in fightSwords.Values)
            {
                team = candidate?.Team(teamId);
                if (team != null) { swords = candidate; break; }
            }
            if (team == null) return false;
            bool changed = false;
            foreach (GmParser.TeamChange change in changes ?? Enumerable.Empty<GmParser.TeamChange>())
            {
                if (change == null) continue;
                if (change.IsAdded) { team.SetMember(change.Member); changed = true; }
                else changed |= team.RemoveMember(change.RemovedId);
            }
            if (changed) ActorUpdated?.Invoke(swords);
            return true;
        }

        public bool RemoveFightSwords(long fightId)
        {
            if (fightSwords == null || !fightSwords.TryRemove(fightId, out FightSwordsActor removed)) return false;
            ActorRemoved?.Invoke(removed);
            return true;
        }

        public void SetGroundObject(GroundObject item)
        {
            if (item == null) return;
            GroundObjects[item.CellId] = item;
            GroundObjectChanged?.Invoke(item.CellId);
        }

        public bool RemoveGroundObject(int cellId)
        {
            if (groundObjects == null || !groundObjects.TryRemove(cellId, out GroundObject ignored)) return false;
            GroundObjectChanged?.Invoke(cellId);
            return true;
        }

        public void SetObjectState(InteractiveObjectState state)
        {
            if (state == null) return;
            ObjectStates[state.CellId] = state;
            ObjectStateChanged?.Invoke(state.CellId);
        }

        /// <summary>
        /// Applique <c>GDC</c> comme <c>MapHandler.updateCell</c> : le masque hexadécimal choisit les champs remplacés.
        /// Le bot tient compte de la ligne de vue (4096) et du type de déplacement (2048) ; les bits graphiques (sol, objets,
        /// niveau, pente…) sont gardés dans les dix caractères effectifs de la cellule (<see cref="CellDataOf"/>) pour que
        /// l'affichage reconstruise la cellule (lot X7 : porte de labyrinthe, piège du Sram). Sans données, la cellule
        /// revient à son état d'origine (<c>initializeCell</c>).
        /// </summary>
        public bool ApplyCellUpdate(CellUpdate update)
        {
            if (update == null || update.CellId < 0 || update.CellId > short.MaxValue) return false;
            Cell cell = GetCellFromId((short)update.CellId);
            if (cell == null) return false;
            if (update.Data == null)
            {
                if (originalCells == null || !originalCells.TryRemove(update.CellId, out CellSnapshot original)) return false;
                cell.C_Types = original.Movement;
                cell.LineofSight = original.LineOfSight;
                cellData?.TryRemove(update.CellId, out string ignored);
                CellUpdated?.Invoke(update.CellId);
                return true;
            }
            if (update.Data.Length < 10 || update.Data.Any(character => Array.IndexOf(Hash.caracteres_array, character) < 0)) return false;
            if (!int.TryParse(update.Mask, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int mask)) mask = 0;
            // Instantané pris à la première modification ; il devient « permanent » dès qu'un GDC permanent touche la cellule
            // (niveau 1 du client, que cleanMap(1) remet à l'état d'origine au début d'un combat : voir ClearForFight).
            var snapshot = new CellSnapshot(cell.C_Types, cell.LineofSight, update.Permanent);
            LazyInitializer.EnsureInitialized(ref originalCells).AddOrUpdate(update.CellId, snapshot,
                (id, previous) => update.Permanent && !previous.Permanent ? previous.AsPermanent() : previous);
            int[] data = update.Data.Select(character => (int)Hash.get_Hash(character)).ToArray();
            if ((mask & 4096) != 0) cell.LineofSight = (data[0] & 1) == 1;
            if ((mask & 2048) != 0) cell.C_Types = (CellTypes)((data[2] & 56) >> 3);
            string current = CellDataOf(update.CellId);
            // MapData hors de l'alphabet (carte corrompue) : seuls la ligne de vue et le déplacement sont appliqués.
            if (current != null && current.All(character => Array.IndexOf(Hash.caracteres_array, character) >= 0))
            {
                string merged = MergeCellData(current, update.Data.Substring(0, 10), mask);
                if (merged != current) LazyInitializer.EnsureInitialized(ref cellData)[update.CellId] = merged;
            }
            CellUpdated?.Invoke(update.CellId);
            return true;
        }

        /// <summary>
        /// Dix caractères effectifs de la cellule : ceux de <see cref="MapData"/>, champs remplacés par les <c>GDC</c> reçus
        /// (<see cref="ApplyCellUpdate"/>) ; null hors de la carte ou sans données de carte.
        /// </summary>
        public string CellDataOf(int cellId)
        {
            string data = MapData;
            if (data == null || cellId < 0 || (cellId + 1) * 10 > data.Length) return null;
            if (cellData != null && cellData.TryGetValue(cellId, out string current)) return current;
            return data.Substring(cellId * 10, 10);
        }

        /// <summary>
        /// Dix caractères d'une cellule après un <c>GDC</c> : les bits des champs du masque (<see cref="CellFieldBits"/>) pris dans
        /// <paramref name="incoming"/>, les autres gardés de <paramref name="current"/> (dix caractères chacun, de l'alphabet de
        /// <see cref="Hash"/>).
        /// </summary>
        public static string MergeCellData(string current, string incoming, int mask)
        {
            if (current == null || incoming == null || current.Length != 10 || incoming.Length != 10) throw new ArgumentException("Une cellule compte dix caractères.");
            int[] bits = new int[10];
            for (int field = 0; field < CellFieldBits.GetLength(0); field++)
                if ((mask & CellFieldBits[field, 0]) != 0) bits[CellFieldBits[field, 1]] |= CellFieldBits[field, 2];
            var merged = new char[10];
            for (int i = 0; i < 10; i++)
            {
                int before = Array.IndexOf(Hash.caracteres_array, current[i]), after = Array.IndexOf(Hash.caracteres_array, incoming[i]);
                if (before < 0 || after < 0) throw new ArgumentException("Caractère inconnu dans les données de cellule.");
                merged[i] = Hash.caracteres_array[(before & ~bits[i]) | (after & bits[i])];
            }
            return new string(merged);
        }

        /// <summary>
        /// <c>GJK</c> : <c>Game.onJoin</c> du client appelle <c>cleanMap(1)</c>, sur la même carte. Les acteurs, les épées et les
        /// objets au sol disparaissent ; les états <c>GDF</c> restent (le client ne fait que changer l'image de l'objet). Comme
        /// <c>initializeMap(1)</c>, les cellules modifiées par un <c>GDC</c> permanent (troisième champ différent de 0, niveau 1
        /// du client, celui des objets au sol) reprennent leur état d'origine ; celles d'un <c>GDC</c> non permanent gardent leur
        /// modification et leur instantané, pour un <c>GDC&lt;cellule&gt;</c> de restauration ultérieur.
        /// </summary>
        public void ClearForFight()
        {
            bool any = (actors?.Count ?? 0) > 0 || (fightSwords?.Count ?? 0) > 0 || Self != null;
            actors?.Clear();
            fightSwords?.Clear();
            Self = null;
            var removedObjects = new List<int>();
            if (groundObjects != null)
                foreach (int cellId in groundObjects.Keys.ToArray())
                    if (groundObjects.TryRemove(cellId, out GroundObject ignored)) removedObjects.Add(cellId);
            var restoredCells = new List<int>();
            if (originalCells != null)
                foreach (KeyValuePair<int, CellSnapshot> entry in originalCells.ToArray())
                {
                    if (!entry.Value.Permanent || !originalCells.TryRemove(entry.Key, out CellSnapshot original)) continue;
                    cellData?.TryRemove(entry.Key, out string ignored);
                    Cell cell = GetCellFromId((short)entry.Key);
                    if (cell == null) continue;
                    cell.C_Types = original.Movement;
                    cell.LineofSight = original.LineOfSight;
                    restoredCells.Add(entry.Key);
                }
            if (any) ActorsCleared?.Invoke();
            foreach (int cellId in removedObjects) GroundObjectChanged?.Invoke(cellId);
            foreach (int cellId in restoredCells) CellUpdated?.Invoke(cellId);
        }

        /// <summary>Retire acteurs, épées, objets au sol, états et modifications de cellules (changement de carte).</summary>
        public void ClearActors()
        {
            bool any = (actors?.Count ?? 0) > 0 || (fightSwords?.Count ?? 0) > 0 || Self != null;
            actors?.Clear();
            fightSwords?.Clear();
            groundObjects?.Clear();
            objectStates?.Clear();
            originalCells?.Clear();
            cellData?.Clear();
            Self = null;
            if (any) ActorsCleared?.Invoke();
        }

        private void DisposeActors()
        {
            ClearActors();
            actors = null;
            ActorAdded = null;
            ActorRemoved = null;
            ActorUpdated = null;
            ActorsCleared = null;
            CellUpdated = null;
            GroundObjectChanged = null;
            ObjectStateChanged = null;
            MapChanging = null;
        }

        private struct CellSnapshot
        {
            public CellSnapshot(CellTypes movement, bool lineOfSight, bool permanent) { Movement = movement; LineOfSight = lineOfSight; Permanent = permanent; }
            public CellTypes Movement { get; }
            public bool LineOfSight { get; }
            /// <summary>Au moins un <c>GDC</c> permanent depuis l'instantané : la cellule revient à l'origine au début d'un combat.</summary>
            public bool Permanent { get; }
            public CellSnapshot AsPermanent() => new CellSnapshot(Movement, LineOfSight, true);
        }
    }
}
