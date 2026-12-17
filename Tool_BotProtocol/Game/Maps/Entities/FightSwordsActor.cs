using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Tool_BotProtocol.Game.Maps.Entities
{
    /// <summary>
    /// Épées d'un combat en cours sur la carte : <c>Gc+&lt;combat&gt;;&lt;type&gt;|&lt;équipe&gt;;&lt;cellule&gt;;&lt;typeÉquipe&gt;;&lt;alignement&gt;|…</c>
    /// (<c>SocketManager.GAME_SEND_GAME_ADDFLAG_PACKET_TO_MAP</c>, <c>Game.onChallenge</c>), retirées par <c>Gc-&lt;combat&gt;</c>.
    /// Rangées dans <c>Map.FightSwords</c> par identifiant de combat (celui de l'initiateur chez StarLoco).
    /// </summary>
    public sealed class FightSwordsActor : MapActor
    {
        public FightSwordsActor(long fightId, int fightType, IReadOnlyList<FightTeamFlag> teams)
        {
            Id = fightId;
            FightType = fightType;
            Teams = teams ?? new FightTeamFlag[0];
            FightTeamFlag first = Teams.FirstOrDefault();
            if (first != null) CellId = first.CellId;
        }

        public override ActorKind Kind => ActorKind.FightSwords;
        public long FightId => Id;
        /// <summary>Type de combat : 0 défi, 4 contre des monstres, 5 percepteur… (premier champ après l'identifiant).</summary>
        public int FightType { get; }
        public IReadOnlyList<FightTeamFlag> Teams { get; }

        public override string DisplayName => "Combat #" + Id.ToString(CultureInfo.InvariantCulture);

        /// <summary>Équipe du combat par son identifiant (celui de son épée), ou <c>null</c>.</summary>
        public FightTeamFlag Team(long teamId) => Teams.FirstOrDefault(team => team != null && team.TeamId == teamId);
    }

    /// <summary>Nature d'un combattant annoncé par <c>Gt</c>, déduite de son nom comme <c>Game.onTeam</c> du client.</summary>
    public enum FightTeamMemberKind { Player, Monster, Collector }

    /// <summary>
    /// Un combattant d'une équipe vue de la carte : <c>+&lt;id&gt;;&lt;nom&gt;;&lt;niveau&gt;</c> de <c>Gt</c>. Le nom reçu est celui d'un
    /// joueur, le modèle d'un monstre (un nombre) ou <c>&lt;prénom&gt;,&lt;nom&gt;</c> (base 36) d'un percepteur. Immuable.
    /// </summary>
    public sealed class FightTeamMember
    {
        internal FightTeamMember(string id, string rawName, string name, string levelText, FightTeamMemberKind kind)
        {
            Id = id ?? string.Empty; RawName = rawName ?? string.Empty; Name = name ?? string.Empty; LevelText = levelText ?? string.Empty; Kind = kind;
            Level = int.TryParse(LevelText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int level) ? level : 0;
        }

        /// <summary>Identifiant tel que reçu : clé de <c>Team._aPlayers</c> dans le client.</summary>
        public string Id { get; }
        public string RawName { get; }
        public string Name { get; }
        /// <summary>Niveau tel que reçu (le client l'écrit sans le lire).</summary>
        public string LevelText { get; }
        /// <summary>Niveau lu, 0 s'il est illisible.</summary>
        public int Level { get; }
        public FightTeamMemberKind Kind { get; }
        /// <summary>Ligne de la surtête des épées : <c>nom(niveau)</c>, sans espace, comme <c>Team.name</c>.</summary>
        public string Line => Name + "(" + LevelText + ")";
    }

    /// <summary>
    /// Une équipe d'un combat de la carte : épée posée sur sa cellule, et ses combattants annoncés par <c>Gt</c>
    /// (<c>Team.addPlayer</c> / <c>removePlayer</c>). Les combattants se lisent depuis n'importe quel fil.
    /// </summary>
    public sealed class FightTeamFlag
    {
        private readonly object sync = new object();
        private readonly List<FightTeamMember> members = new List<FightTeamMember>();

        public FightTeamFlag(long teamId, int cellId, int teamType, int alignment) { TeamId = teamId; CellId = cellId; TeamType = teamType; Alignment = alignment; }
        public long TeamId { get; }
        public int CellId { get; }
        /// <summary>0 joueurs, 1 monstres, 3 percepteur…</summary>
        public int TeamType { get; }
        /// <summary>-1 neutre, sinon camp de l'alignement.</summary>
        public int Alignment { get; }
        public Cell Cell { get; internal set; }

        /// <summary>Combattants connus, dans l'ordre de leur annonce (copie).</summary>
        public IReadOnlyList<FightTeamMember> Members { get { lock (sync) return members.ToArray(); } }
        public int MemberCount { get { lock (sync) return members.Count; } }
        /// <summary><c>Team.totalLevel</c> : somme des niveaux.</summary>
        public int TotalLevel { get { lock (sync) return members.Sum(member => member.Level); } }
        /// <summary><c>Team.name</c> : une ligne <c>nom(niveau)</c> par combattant ; vide tant qu'aucun n'est annoncé.</summary>
        public string MembersText { get { lock (sync) return string.Join("\n", members.Select(member => member.Line)); } }

        /// <summary><c>Team.addPlayer</c> : le même identifiant remplace le combattant à sa place.</summary>
        internal void SetMember(FightTeamMember member)
        {
            if (member == null) return;
            lock (sync)
            {
                int index = members.FindIndex(known => string.Equals(known.Id, member.Id, System.StringComparison.Ordinal));
                if (index >= 0) members[index] = member; else members.Add(member);
            }
        }

        /// <summary><c>Team.removePlayer</c> ; faux si le combattant n'était pas connu.</summary>
        internal bool RemoveMember(string id)
        {
            lock (sync) return members.RemoveAll(known => string.Equals(known.Id, id, System.StringComparison.Ordinal)) > 0;
        }
    }
}
