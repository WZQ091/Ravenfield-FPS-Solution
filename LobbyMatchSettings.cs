using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    [Serializable]
    internal sealed class LobbyMatchSettings
    {
        public string map;
        public bool customMap;
        public string mapWorkshop;
        public string mode;
        public int team;
        public bool night;
        public bool flags;
        public bool allWeapons;
        public bool halloween;
        public string modeFields;
        public string contentJson;

        private static readonly MethodInfo DeserializeGameInfo = AccessTools.DeclaredMethod(
            typeof(SerializedGameInfo), "Deserialize", new[] { typeof(GameInfoContainer), typeof(string) });

        public static LobbyMatchSettings Capture(MapEntryData map, GameModeParameters parameters)
        {
            var config = parameters.configuration;
            var values = new List<string[]>();
            AddFields(values, config.integers, "int");
            AddFields(values, config.floats, "float");
            AddFields(values, config.ranges, "range");
            AddFields(values, config.bools, "bool");
            AddFields(values, config.strings, "string");
            AddFields(values, config.dropdowns, "dropdown");
            values.Sort((a, b) =>
            {
                int kind = string.CompareOrdinal(a[0], b[0]);
                return kind == 0 ? string.CompareOrdinal(a[1], b[1]) : kind;
            });
            var gameInfo = GameManager.instance.gameInfo;
            var content = new SerializedGameInfo(gameInfo, null)
            {
                teamInfo = new[] { new SerializedTeamInfo(gameInfo.team[0]), new SerializedTeamInfo(gameInfo.team[1]) }
            };
            return new LobbyMatchSettings
            {
                map = MapId(map),
                customMap = map.isCustomMap,
                mapWorkshop = map.isCustomMap ? WorkshopId(map.sourceMod) : "",
                mode = parameters.gameMode.name,
                team = parameters.playerTeam,
                night = parameters.nightMode,
                flags = parameters.configFlags,
                allWeapons = parameters.playerHasAllWeapons,
                halloween = parameters.halloweenMode,
                modeFields = LobbyFieldPacket.Encode(values),
                contentJson = JsonUtility.ToJson(content)
            };
        }

        private static void AddFields<T>(List<string[]> values, IDictionary<string, T> fields, string kind)
        {
            foreach (var pair in fields)
                values.Add(new[] { kind, pair.Key, pair.Value is float number
                    ? number.ToString("R", CultureInfo.InvariantCulture)
                    : Convert.ToString(pair.Value, CultureInfo.InvariantCulture) });
        }

        public void Resolve(out MapEntryData mapEntry, out GameModeParameters parameters)
        {
            parameters = ResolveParameters();
            mapEntry = FindMap();
            if (mapEntry == null)
                throw new InvalidOperationException($"Server could not find map '{map}'{(customMap ? $" (Workshop {mapWorkshop})" : "")}.");
        }

        internal bool HasSelectedMap() => FindMap() != null;

        public GameModeParameters ResolveParameters()
        {
            if (team < 0 || team > 1)
                throw new InvalidOperationException($"Select Eagle or Raven. Native player team index: {team}.");
            if (string.IsNullOrEmpty(map) || string.IsNullOrEmpty(mode))
                throw new InvalidOperationException("Configuration is missing the map or game mode.");
            string[][] fields = LobbyFieldPacket.Decode(modeFields);
            ReadContent();

            var gameMode = GameManager.GetBuiltInGameModeByName(mode);
            if (gameMode == null || (gameMode != GameModeInfo.officialPointMatch && gameMode != GameModeInfo.officialBattle &&
                gameMode != GameModeInfo.officialDomination))
                throw new InvalidOperationException("Supported modes: Battle, Point Match and Domination.");
            var parameters = GameModeParameters.CreateForGameMode(gameMode);
            parameters.playerTeam = team;
            parameters.nightMode = night;
            parameters.configFlags = flags;
            parameters.halloweenMode = halloween;
            parameters.playerHasAllWeapons = allWeapons;
            var config = parameters.configuration;
            foreach (string[] field in fields)
            {
                string key = field[1];
                string value = field[2];
                if (string.IsNullOrEmpty(key))
                    throw new InvalidOperationException("Invalid game mode setting.");
                switch (field[0])
                {
                    case "int": config.SetInt(key, int.Parse(value, CultureInfo.InvariantCulture)); break;
                    case "float": config.SetFloat(key, ParseFloat(value)); break;
                    case "range": config.SetRange(key, ParseFloat(value)); break;
                    case "bool": config.SetBool(key, bool.Parse(value)); break;
                    case "string": config.SetString(key, value); break;
                    case "dropdown": config.SetDropdown(key, int.Parse(value, CultureInfo.InvariantCulture)); break;
                    default: throw new InvalidOperationException("Unknown game mode setting type.");
                }
            }
            if (parameters.GetTeamCount0() < 0 || parameters.GetTeamCount0() > 1000 ||
                parameters.GetTeamCount1() < 0 || parameters.GetTeamCount1() > 1000)
                throw new InvalidOperationException("Bot amounts must be between 0 and 1000 per team.");
            return parameters;
        }

        public string ApplyContent()
        {
            SerializedGameInfo gameInfo = ReadContent();
            SerializedMutatorInfo[] mutators = gameInfo.mutatorInfo ?? Array.Empty<SerializedMutatorInfo>();
            MutatorEntryData[] entries = ResolveMutators(mutators);
            // Use embedded configuration only. Never resolve a remote filesystem path.
            gameInfo.teamFilePaths = null;
            gameInfo.team0UnlinkedInfo = null;
            gameInfo.team1UnlinkedInfo = null;
            gameInfo.mutatorInfo = null;
            var info = GameInfoContainer.Default();
            DeserializeGameInfo.Invoke(gameInfo, new object[] { info, "" });
            info.activeMutators.Clear();
            for (int i = 0; i < entries.Length; i++)
            {
                MutatorEntryData entry = entries[i];
                info.activeMutators.Add(entry);
                var configuration = ModManager.GetMutatorConfiguration(entry);
                if (entry.configuration == null || configuration == null)
                    continue;
                configuration.SetToDefaultValues(entry.configuration);
                if (mutators[i].fields != null)
                    foreach (var field in mutators[i].fields)
                        configuration.Deserialize(field.id, field.serializedValue);
            }
            GameManager.SetGameInfo(info);
            return entries.Length == 0 ? "none" : string.Join(", ", Array.ConvertAll(entries, entry => entry.name));
        }

        public void ValidateMutators() =>
            ResolveMutators(ReadContent().mutatorInfo ?? Array.Empty<SerializedMutatorInfo>());

        private static MutatorEntryData[] ResolveMutators(SerializedMutatorInfo[] mutators)
        {
            var resolved = new MutatorEntryData[mutators.Length];
            for (int i = 0; i < mutators.Length; i++)
            {
                SerializedMutatorInfo requested = mutators[i];
                if (requested == null || string.IsNullOrWhiteSpace(requested.name))
                    throw new InvalidOperationException("Invalid Mutator reference in the match configuration.");
                if (ModManager.instance != null)
                    foreach (MutatorEntryData entry in ModManager.instance.loadedMutators)
                    {
                        ModInformation source = entry?.sourceMod;
                        if (source == null || !string.Equals(entry.name, requested.name, StringComparison.Ordinal))
                            continue;
                        ulong item = source.workshopItemId.m_PublishedFileId;
                        if (requested.sourceWorkshopId != 0 ? item != requested.sourceWorkshopId :
                            item != 0 || !string.Equals(source.directoryName, requested.sourceDirectory, StringComparison.Ordinal))
                            continue;
                        if (entry.mutatorPrefab == null)
                            continue;
                        if (resolved[i] != null && !ReferenceEquals(resolved[i], entry))
                            throw new InvalidOperationException($"Multiple Mutators match '{requested.name}' (Workshop {requested.sourceWorkshopId}).");
                        resolved[i] = entry;
                    }
                if (resolved[i] == null)
                    throw new InvalidOperationException($"Mutator '{requested.name}' is unavailable (Workshop {requested.sourceWorkshopId}, source '{requested.sourceDirectory}').");
            }
            return resolved;
        }

        public SortedSet<ulong> GetWorkshopItems()
        {
            var items = new SortedSet<ulong>();
            if (customMap && ulong.TryParse(mapWorkshop, NumberStyles.None, CultureInfo.InvariantCulture, out ulong mapId))
                items.Add(mapId);

            SerializedGameInfo content = ReadContent();
            foreach (SerializedTeamInfo faction in content.teamInfo)
            {
                items.Add(faction.skin?.sourceWorkshopId ?? 0);
                if (faction.availableWeapons != null)
                    foreach (var weapon in faction.availableWeapons)
                        items.Add(weapon.sourceWorkshopId);
                if (faction.vehicleConfiguration != null)
                    foreach (var vehicle in faction.vehicleConfiguration)
                        items.Add(vehicle.sourceWorkshopId);
                if (faction.turretConfiguration != null)
                    foreach (var turret in faction.turretConfiguration)
                        items.Add(turret.sourceWorkshopId);
            }
            if (content.mutatorInfo != null)
                foreach (var mutator in content.mutatorInfo)
                    items.Add(mutator.sourceWorkshopId);

            items.Remove(0);
            return items;
        }

        private SerializedGameInfo ReadContent()
        {
            if (string.IsNullOrEmpty(contentJson))
                throw new InvalidOperationException("Team and mutator configuration is missing. Sync with the same plugin version on both PCs.");
            var gameInfo = JsonUtility.FromJson<SerializedGameInfo>(contentJson);
            if (gameInfo?.teamInfo?.Length != 2 || gameInfo.teamInfo[0] == null || gameInfo.teamInfo[1] == null)
                throw new InvalidOperationException("Could not decode the two faction loadouts. The selected player team is valid.");
            return gameInfo;
        }

        private MapEntryData FindMap()
        {
            if (!customMap)
                return GameManager.ResolveMapByName(map, ModInformation.OfficialContent);
            if (ModManager.instance == null)
                return null;
            MapEntryData found = null;
            foreach (ModInformation mod in ModManager.instance.mods)
            {
                if (mod == null || !mod.enabled || mod.mapEntries == null || WorkshopId(mod) != mapWorkshop)
                    continue;
                foreach (MapEntryData entry in mod.mapEntries.Values)
                {
                    if (entry == null || !entry.isCustomMap || !string.Equals(map, MapId(entry), StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (found != null && !ReferenceEquals(entry, found))
                        return null;
                    found = entry;
                }
            }
            return found;
        }

        private static string MapId(MapEntryData entry) => entry.isCustomMap ? Path.GetFileName(entry.sceneName) : entry.sceneName;
        private static string WorkshopId(ModInformation mod) => mod == null ? "" : mod.workshopItemId.ToString();

        private static float ParseFloat(string value)
        {
            float result = float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (float.IsInfinity(result) || float.IsNaN(result))
                throw new InvalidOperationException("Invalid numeric game mode setting.");
            return result;
        }

    }
}
