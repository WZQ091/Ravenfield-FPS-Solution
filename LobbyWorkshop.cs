using System;
using System.Collections.Generic;
using HarmonyLib;
using Steamworks;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class LobbyWorkshop
    {
        private readonly SortedSet<ulong> items;
        private readonly HashSet<ulong> subscriptions = new HashSet<ulong>();
        private readonly HashSet<ulong> downloads = new HashSet<ulong>();
        private readonly LobbyMatchSettings settings;
        private bool downloadedContent;
        private bool reloaded;

        public LobbyWorkshop(LobbyMatchSettings settings)
        {
            this.settings = settings;
            items = settings.GetWorkshopItems();
            if (items.Count > 512)
                throw new InvalidOperationException("The match references more than 512 Workshop items.");
        }

        // A null result means the required content can be resolved by the game.
        public string Prepare()
        {
            if (items.Count == 0 && !settings.customMap)
                return null;

            ModManager mods = ModManager.instance;
            if (mods.noWorkshopMods)
                throw new InvalidOperationException("Remove -noworkshopmods from the server launch options and restart Ravenfield.");
            if (mods.noContentMods)
                throw new InvalidOperationException("Remove -nocontentmods from the server launch options and restart Ravenfield.");
            if (!mods.contentHasFinishedLoading)
                return "Server is loading Workshop content into Ravenfield...";

            SteamworksWrapper steam = GameManager.instance.steamworks;
            bool steamReady = steam != null && steam.isInitialized;
            bool needsReload = downloadedContent || (settings.customMap && !settings.HasSelectedMap());
            bool refreshList = settings.customMap && !settings.HasSelectedMap();
            int awaiting = 0;
            ulong nextItem = 0;
            foreach (ulong item in items)
            {
                var id = new PublishedFileId_t(item);
                ModInformation mod = FindMod(mods, id);
                if (!steamReady)
                {
                    if (mod == null || !mod.enabled || !mod.HasLoadedContent() || mod.contentError)
                        throw new InvalidOperationException($"Server Steam is unavailable for Workshop item {item}.");
                    continue;
                }
                needsReload |= mod == null || !mod.enabled || !mod.HasLoadedContent() || mod.contentError;
                refreshList |= mod == null;

                var state = (EItemState)SteamUGC.GetItemState(id);
                if ((state & EItemState.k_EItemStateSubscribed) == 0 && subscriptions.Add(item))
                    steam.SubscribeToItem(id);

                const EItemState pending = EItemState.k_EItemStateNeedsUpdate |
                    EItemState.k_EItemStateDownloading | EItemState.k_EItemStateDownloadPending;
                const EItemState ready = EItemState.k_EItemStateSubscribed | EItemState.k_EItemStateInstalled;
                if ((state & ready) != ready || (state & pending) != 0)
                {
                    downloadedContent = true;
                    if ((state & EItemState.k_EItemStateSubscribed) != 0 &&
                        (state & (EItemState.k_EItemStateDownloading | EItemState.k_EItemStateDownloadPending)) == 0 &&
                        !downloads.Contains(item) && SteamUGC.DownloadItem(id, true))
                        downloads.Add(item);
                    if (awaiting++ == 0)
                        nextItem = item;
                    continue;
                }

            }

            if (awaiting != 0)
                return $"Server is preparing {awaiting}/{items.Count} Workshop item(s) in Steam. Next item: {nextItem}.";

            if (reloaded || !needsReload)
                return null;

            if (refreshList)
                mods.SetupModInformationList();
            foreach (ulong item in items)
            {
                var id = new PublishedFileId_t(item);
                ModInformation mod = FindMod(mods, id);
                if (mod == null)
                    throw new InvalidOperationException($"Workshop item {item} is installed but absent from the server mod list.");
                if (!mod.enabled)
                    AccessTools.DeclaredMethod(typeof(ModInformation), "SetEnabled").Invoke(mod, new object[] { true });
                if (!mod.HasLoadedContent() && !mod.TryLoadContent())
                    throw new InvalidOperationException($"Ravenfield could not read Workshop item {item}.");
            }

            reloaded = true;
            mods.ContentChanged();
            mods.ReloadModContent();
            return "Server is reloading Workshop content in Ravenfield...";
        }

        private static ModInformation FindMod(ModManager manager, PublishedFileId_t id) =>
            manager.mods.Find(mod => mod != null && mod.workshopItemId == id);
    }
}

