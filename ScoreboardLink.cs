using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class ScoreboardLink
    {
        public const uint Magic = 0x31424652; // RFB1
        private const int BatchSize = 10;
        private static readonly AccessTools.FieldRef<ScoreboardUi, Dictionary<int, List<ScoreboardActorEntry>>> TeamEntries =
            AccessTools.FieldRefAccess<ScoreboardUi, Dictionary<int, List<ScoreboardActorEntry>>>("entriesOfTeam");
        private readonly Dictionary<int, Actor> actors = new Dictionary<int, Actor>();
        private readonly List<AiActorController> squadMembers = new List<AiActorController>();
        private static readonly AccessTools.FieldRef<Actor, Vector3> CachedPosition =
            AccessTools.FieldRefAccess<Actor, Vector3>("cachedPosition");
        private Squad clientSquad;
        private readonly byte[] buffer = new byte[1200];
        private readonly BinaryWriter writer;
        private ActorManager hostManager;
        private int cursor;
        private float nextSend;
        private GameObject storage;
        private Actor killerIdentity;

        public ScoreboardLink() => writer = new BinaryWriter(new MemoryStream(buffer));

        public void Send(ActorManager manager, float now, Action<byte[], int> send)
        {
            if (hostManager != manager)
            {
                hostManager = manager;
                cursor = 0;
                nextSend = 0f;
            }
            if (now < nextSend || ScoreboardUi.instance == null || manager.actors.Count == 0)
                return;

            nextSend = now + 0.1f;
            writer.BaseStream.Position = 0;
            writer.Write(Magic);
            writer.Write((byte)0);
            int count = 0;
            for (int inspected = 0; inspected < BatchSize && inspected < manager.actors.Count; inspected++)
            {
                if (cursor >= manager.actors.Count)
                    cursor = 0;
                Actor actor = manager.actors[cursor++];
                if (actor == null || actor.team < 0 || actor.team > 1)
                    continue;
                bool linkedPlayer = BotDiagnosticsPlugin.IsLinkedRemoteActor(actor);
                if (!linkedPlayer && !actor.aiControlled && actor != manager.player)
                    continue;
                if (linkedPlayer && actor.scoreboardEntry == null)
                    ScoreboardUi.AddEntryForActor(actor);
                ScoreboardActorEntry entry = actor.scoreboardEntry;
                writer.Write(linkedPlayer ? -1 : actor.actorIndex);
                writer.Write((byte)actor.team);
                writer.Write(entry == null ? 0 : entry.kills);
                writer.Write(entry == null ? 0 : entry.deaths);
                writer.Write(entry == null ? 0 : entry.flagCaptures);
                writer.Write(entry == null ? 0 : entry.vehicleKills);
                writer.Write(BotDiagnosticsPlugin.IsLinkedSquadMember(actor));
                writer.Write(actor.dead ? 0f : actor.health);
                string name = actor.name ?? "";
                writer.Write(name.Length <= 24 ? name : name.Substring(0, 24));
                count++;
            }

            if (count != 0)
            {
                buffer[4] = (byte)count;
                send(buffer, (int)writer.BaseStream.Position);
            }
        }

        public void Receive(byte[] packet)
        {
            if (packet.Length < 5 || packet.Length > buffer.Length || packet[4] > BatchSize || ScoreboardUi.instance == null)
                return;

            using (var reader = new BinaryReader(new MemoryStream(packet, 5, packet.Length - 5)))
            {
                try
                {
                    for (int i = 0; i < packet[4]; i++)
                    {
                        int id = reader.ReadInt32();
                        int team = reader.ReadByte();
                        int kills = reader.ReadInt32();
                        int deaths = reader.ReadInt32();
                        int flags = reader.ReadInt32();
                        int vehicles = reader.ReadInt32();
                        bool inSquad = reader.ReadBoolean();
                        float health = reader.ReadSingle();
                        string name = reader.ReadString();
                        if (id < -1 || id > RealBotSnapshot.ActorIdMask || team > 1 || name.Length > 24)
                            return;

                        Actor actor = id == -1 ? ActorManager.instance?.player : GetActor(id, team, name);
                        if (id >= 0 && actor != null && actor.controller is AiActorController controller)
                        {
                            actor.health = health;
                            actor.dead = health <= 0f;
                            if (inSquad && !actor.dead && !squadMembers.Contains(controller))
                                squadMembers.Add(controller);
                            else if (!inSquad || actor.dead)
                                RemoveSquadMember(id);
                        }
                        ScoreboardActorEntry entry = actor == null ? null : actor.scoreboardEntry;
                        if (entry == null || (entry.kills == kills && entry.deaths == deaths &&
                            entry.flagCaptures == flags && entry.vehicleKills == vehicles))
                            continue;
                        entry.kText.text = (entry.kills = kills).ToString();
                        entry.dText.text = (entry.deaths = deaths).ToString();
                        entry.fText.text = (entry.flagCaptures = flags).ToString();
                        entry.vText.text = (entry.vehicleKills = vehicles).ToString();
                        entry.Sort();
                    }
                }
                catch (IOException) { }
                catch (FormatException) { }
            }
        }

        public Actor GetActor(int id, int team, string name)
        {
            if (!actors.TryGetValue(id, out Actor actor) || actor == null)
            {
                if (actors.Count >= RealBotSnapshot.MaxBots)
                    return null;
                if (storage == null)
                {
                    storage = new GameObject("Remote scoreboard identities");
                    storage.SetActive(false);
                }
                var identity = new GameObject("Remote Bot identity");
                identity.transform.SetParent(storage.transform, false);
                actor = identity.AddComponent<Actor>();
                actor.aiControlled = true;
                actor.controller = identity.AddComponent<AiActorController>();
                actor.controller.actor = actor;
                actor.team = team;
                actors[id] = actor;
            }
            if (actor.name != name)
                actor.name = name;
            if (actor.scoreboardEntry == null && ScoreboardUi.instance != null)
                ScoreboardUi.AddEntryForActor(actor);
            return actor;
        }

        internal void RefreshSquad()
        {
            Squad squad = ActorManager.instance?.player?.controller?.GetSquad();
            if (!ReferenceEquals(clientSquad, squad))
            {
                foreach (AiActorController member in squadMembers)
                    DetachSquadMember(member);
                clientSquad = squad;
            }
            if (clientSquad == null)
                return;
            foreach (AiActorController member in squadMembers)
                if (member != null && !member.actor.dead && !clientSquad.members.Contains(member))
                    clientSquad.AddMember(member);
        }

        internal bool IsMirroredSquad(Squad squad) =>
            squad != null && ReferenceEquals(squad, clientSquad) && squadMembers.Count != 0;

        internal bool IsSquadIdentity(Actor actor) =>
            actor != null && actor.controller is AiActorController member && squadMembers.Contains(member);

        internal void UpdateSquadPose(int id, Vector3 position, Quaternion rotation)
        {
            if (actors.TryGetValue(id, out Actor actor) && actor != null &&
                actor.controller is AiActorController member && member.squad != null)
            {
                CachedPosition(actor) = position;
                actor.transform.SetPositionAndRotation(position, rotation);
            }
        }

        internal void RemoveSquadMember(int id)
        {
            if (actors.TryGetValue(id, out Actor actor) && actor != null &&
                actor.controller is AiActorController member && squadMembers.Remove(member))
                DetachSquadMember(member);
        }

        private void DetachSquadMember(AiActorController member)
        {
            if (member == null || clientSquad == null)
                return;
            if (clientSquad.members.Contains(member))
                clientSquad.DropMember(member);
            if (member.squad == clientSquad)
                member.squad = null;
        }

        internal Actor GetKillerIdentity(int team, string name)
        {
            if (killerIdentity == null)
            {
                if (storage == null)
                {
                    storage = new GameObject("Remote scoreboard identities");
                    storage.SetActive(false);
                }
                var identity = new GameObject("Remote killer identity");
                identity.transform.SetParent(storage.transform, false);
                killerIdentity = identity.AddComponent<Actor>();
            }
            killerIdentity.team = team;
            killerIdentity.name = name;
            return killerIdentity;
        }

        public void Clear()
        {
            foreach (AiActorController member in squadMembers)
                DetachSquadMember(member);
            clientSquad = null;
            foreach (Actor actor in actors.Values)
            {
                if (actor == null || actor.scoreboardEntry == null)
                    continue;
                if (ScoreboardUi.instance != null && TeamEntries(ScoreboardUi.instance).TryGetValue(actor.team, out var entries))
                    entries.Remove(actor.scoreboardEntry);
                Object.Destroy(actor.scoreboardEntry.gameObject);
            }
            if (storage != null)
                Object.Destroy(storage);
            storage = null;
            killerIdentity = null;
            actors.Clear();
            squadMembers.Clear();
        }
    }
}
