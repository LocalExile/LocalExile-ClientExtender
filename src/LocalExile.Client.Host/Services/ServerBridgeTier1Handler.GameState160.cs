using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Services;

public sealed partial class ServerBridgeTier1Handler
{
    // LECE 1.6.0 — Game-State (Inventory, Stash, Items, Buffs, Player, Actor, Terrain, Passives, World Hover, Lifecycle)
    private const string MsgQueryInventoryItems = "Tier1QueryInventoryItems";
    private const string MsgInventoryItemsResponse = "Tier1InventoryItemsResponse";
    private const string MsgQueryStashTabs = "Tier1QueryStashTabs";
    private const string MsgStashTabsResponse = "Tier1StashTabsResponse";
    private const string MsgSelectStashTab = "Tier1SelectStashTab";
    private const string MsgSelectStashTabResponse = "Tier1SelectStashTabResponse";
    private const string MsgQueryItemDetails = "Tier1QueryItemDetails";
    private const string MsgItemDetailsResponse = "Tier1ItemDetailsResponse";
    private const string MsgQueryEntityBuffs = "Tier1QueryEntityBuffs";
    private const string MsgEntityBuffsResponse = "Tier1EntityBuffsResponse";
    private const string MsgQueryPlayerIdentity = "Tier1QueryPlayerIdentity";
    private const string MsgPlayerIdentityResponse = "Tier1PlayerIdentityResponse";
    private const string MsgQueryActorSkills = "Tier1QueryActorSkills";
    private const string MsgActorSkillsResponse = "Tier1ActorSkillsResponse";
    private const string MsgQueryTerrainGrid = "Tier1QueryTerrainGrid";
    private const string MsgTerrainGridResponse = "Tier1TerrainGridResponse";
    private const string MsgQueryAllocatedPassives = "Tier1QueryAllocatedPassives";
    private const string MsgAllocatedPassivesResponse = "Tier1AllocatedPassivesResponse";
    private const string MsgQueryHoveredWorldEntity = "Tier1QueryHoveredWorldEntity";
    private const string MsgHoveredWorldEntityResponse = "Tier1HoveredWorldEntityResponse";
    private const string MsgCloseAllPanels = "Tier1CloseAllPanels";
    private const string MsgSetPlayerLifecycleSubscription = "Tier1SetPlayerLifecycleSubscription";
    private const string MsgPlayerDied = "Tier1PlayerDied";
    private const string MsgPlayerRespawned = "Tier1PlayerRespawned";
    private const string MsgSetEntityLifecycleSubscription = "Tier1SetEntityLifecycleSubscription";
    private const string MsgEntitySpawned = "Tier1EntitySpawned";
    private const string MsgEntityRemoved = "Tier1EntityRemoved";

    // LECE 1.6.0 — Phase 5 ItemFilter & Camera Gaps
    private const string MsgListItemFilters = "Tier1ListItemFilters";
    private const string MsgListItemFiltersResponse = "Tier1ListItemFiltersResponse";
    private const string MsgSelectItemFilter = "Tier1SelectItemFilter";
    private const string MsgSelectItemFilterResponse = "Tier1SelectItemFilterResponse";
    private const string MsgSetCameraRotation = "Tier1SetCameraRotation";
    private const string MsgScreenToWorld = "Tier1ScreenToWorld";
    private const string MsgScreenToWorldResponse = "Tier1ScreenToWorldResponse";

    private int _playerLifecycleSubRefCount;
    private int _entityLifecycleSubRefCount;
    private bool _hasServerCameraOverrides;

    /// <summary>Whether opt-in player death/respawn lifecycle notifications are currently active.</summary>
    public bool IsPlayerLifecycleSubscriptionActive
    {
        get { lock (_gate) { return _playerLifecycleSubRefCount > 0; } }
    }

    /// <summary>Whether opt-in world entity spawn/remove lifecycle notifications are currently active.</summary>
    public bool IsEntityLifecycleSubscriptionActive
    {
        get { lock (_gate) { return _entityLifecycleSubRefCount > 0; } }
    }

    private void RegisterGameState160Handlers()
    {
        _channelSubs.Add(_systemChannel.On<QueryInventoryItemsDto>(HandleQueryInventoryItems, MsgQueryInventoryItems));
        _channelSubs.Add(_systemChannel.On<QueryStashTabsDto>(HandleQueryStashTabs, MsgQueryStashTabs));
        _channelSubs.Add(_systemChannel.On<SelectStashTabDto>(HandleSelectStashTab, MsgSelectStashTab));
        _channelSubs.Add(_systemChannel.On<QueryItemDetailsDto>(HandleQueryItemDetails, MsgQueryItemDetails));
        _channelSubs.Add(_systemChannel.On<QueryEntityBuffsDto>(HandleQueryEntityBuffs, MsgQueryEntityBuffs));
        _channelSubs.Add(_systemChannel.On<QueryPlayerIdentityDto>(HandleQueryPlayerIdentity, MsgQueryPlayerIdentity));
        _channelSubs.Add(_systemChannel.On<QueryActorSkillsDto>(HandleQueryActorSkills, MsgQueryActorSkills));
        _channelSubs.Add(_systemChannel.On<QueryTerrainGridDto>(HandleQueryTerrainGrid, MsgQueryTerrainGrid));
        _channelSubs.Add(_systemChannel.On<QueryAllocatedPassivesDto>(HandleQueryAllocatedPassives, MsgQueryAllocatedPassives));
        _channelSubs.Add(_systemChannel.On<QueryHoveredWorldEntityDto>(HandleQueryHoveredWorldEntity, MsgQueryHoveredWorldEntity));
        _channelSubs.Add(_systemChannel.On<CloseAllPanelsDto>(HandleCloseAllPanels, MsgCloseAllPanels));
        _channelSubs.Add(_systemChannel.On<SetSubscriptionDto>(HandleSetPlayerLifecycleSubscription, MsgSetPlayerLifecycleSubscription));
        _channelSubs.Add(_systemChannel.On<SetSubscriptionDto>(HandleSetEntityLifecycleSubscription, MsgSetEntityLifecycleSubscription));

        _channelSubs.Add(_systemChannel.On<ListItemFiltersDto>(HandleListItemFilters, MsgListItemFilters));
        _channelSubs.Add(_systemChannel.On<SelectItemFilterDto>(HandleSelectItemFilter, MsgSelectItemFilter));
        _channelSubs.Add(_systemChannel.On<SetCameraRotationDto>(HandleSetCameraRotation, MsgSetCameraRotation));
        _channelSubs.Add(_systemChannel.On<ScreenToWorldDto>(HandleScreenToWorld, MsgScreenToWorld));
    }

    private void ClearGameState160ResourcesCore()
    {
        bool detachPlayer;
        bool detachEntity;
        bool clearCameraOverrides;
        lock (_gate)
        {
            detachPlayer = _playerLifecycleSubRefCount > 0;
            _playerLifecycleSubRefCount = 0;
            detachEntity = _entityLifecycleSubRefCount > 0;
            _entityLifecycleSubRefCount = 0;
            clearCameraOverrides = _hasServerCameraOverrides;
            _hasServerCameraOverrides = false;
        }

        if (detachPlayer && _player is not null)
        {
            _player.PlayerDied -= OnPlayerDied;
            _player.PlayerRespawned -= OnPlayerRespawned;
        }

        if (detachEntity && _world is not null)
        {
            _world.EntitySpawned -= OnEntitySpawned;
            _world.EntityRemoved -= OnEntityRemoved;
        }

        if (clearCameraOverrides && _camera is not null)
        {
            try
            {
                _camera.ClearOverridesForOwner(ServerBridgeModOwner);
            }
            catch
            {
            }
        }
    }

    // -------------------------------------------------------------------------
    // Game-State Query & Command Handlers
    // -------------------------------------------------------------------------

    private void HandleQueryInventoryItems(QueryInventoryItemsDto query)
    {
        if (string.IsNullOrWhiteSpace(query.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            InventorySnapshot? snap = _inventory?.GetInventory(query.InventoryId);
            var itemDtos = new List<InventoryItemDto>(snap?.Items.Count ?? 0);
            if (snap is not null)
            {
                foreach (HoveredItemInfo item in snap.Items)
                {
                    ItemExtraInfo? extra = item.EntityHandle != nint.Zero ? _inventory?.GetItemExtra(item.EntityHandle) : null;
                    itemDtos.Add(new InventoryItemDto(
                        ItemId: item.ItemId,
                        InventoryId: item.InventoryId,
                        GridX: item.GridX,
                        GridY: item.GridY,
                        Width: item.Width,
                        Height: item.Height,
                        MetadataPath: item.MetadataPath,
                        BaseName: item.BaseName,
                        DisplayName: null,
                        StackSize: item.StackSize,
                        MaxStackSize: item.MaxStackSize,
                        Rarity: item.Rarity,
                        IsIdentified: item.IsIdentified,
                        IsCorrupted: item.IsCorrupted || (extra?.IsCorrupted ?? false),
                        ItemLevel: item.ItemLevel,
                        RequiredLevel: extra is not null ? checked((int)extra.RequiredLevel) : 0,
                        ItemClassId: item.ItemClassId,
                        Quality: extra?.Quality ?? 0,
                        SocketCount: extra?.SocketCount ?? 0,
                        IsAccountBound: extra?.IsAccountBound ?? false,
                        BaseHash32: extra?.BaseHash32 ?? 0u,
                        EntityHandle: unchecked((ulong)item.EntityHandle)));
                }
            }

            var dto = new InventorySnapshotDto(
                query.InventoryId,
                snap?.Width ?? 0,
                snap?.Height ?? 0,
                itemDtos);
            _systemChannel.Send(new InventoryItemsResponseDto(query.RequestId, dto), MsgInventoryItemsResponse);
        });
    }

    private void HandleQueryStashTabs(QueryStashTabsDto query)
    {
        if (string.IsNullOrWhiteSpace(query.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            IReadOnlyList<StashTabInfo> tabs = _inventory?.GetStashTabs(query.IncludeGuild) ?? [];
            _systemChannel.Send(new StashTabsResponseDto(query.RequestId, tabs), MsgStashTabsResponse);
        });
    }

    private void HandleSelectStashTab(SelectStashTabDto cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            bool ok = _inventory?.SelectStashTab(cmd.TabIndex, cmd.IsGuild ? StashMode.Guild : StashMode.Personal) ?? false;
            _systemChannel.Send(new SelectStashTabResponseDto(cmd.RequestId, ok), MsgSelectStashTabResponse);
        });
    }

    private void HandleQueryItemDetails(QueryItemDetailsDto query)
    {
        if (string.IsNullOrWhiteSpace(query.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            ItemDetails? det = _inventory?.GetItemDetails(query.InventoryId, query.ItemId);
            ItemDetailsDto? dto = det is null ? null : MapItemDetails(det);
            _systemChannel.Send(new ItemDetailsResponseDto(query.RequestId, dto), MsgItemDetailsResponse);
        });
    }

    private void HandleQueryEntityBuffs(QueryEntityBuffsDto query)
    {
        if (string.IsNullOrWhiteSpace(query.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            IReadOnlyList<ActiveBuffInfo> buffs = _buffs?.GetBuffs(query.EntityId) ?? [];
            var dtos = new BuffSnapshotDto[buffs.Count];
            for (int i = 0; i < buffs.Count; i++)
            {
                ActiveBuffInfo b = buffs[i];
                dtos[i] = new BuffSnapshotDto(
                    BuffId: b.BuffId,
                    DisplayName: b.DisplayName,
                    Stacks: b.Stacks,
                    Charges: b.Charges,
                    Duration: b.Duration,
                    TimeLeft: b.TimeLeft,
                    SourceEntityId: b.SourceEntityId,
                    IsDebuff: b.IsDebuff,
                    IsFlask: b.IsFlask);
            }

            _systemChannel.Send(new EntityBuffsResponseDto(query.RequestId, query.EntityId, dtos), MsgEntityBuffsResponse);
        });
    }

    private void HandleQueryPlayerIdentity(QueryPlayerIdentityDto query)
    {
        if (string.IsNullOrWhiteSpace(query.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            PlayerIdentityInfo? id = _player?.GetIdentity(query.EntityId);
            PlayerIdentityDto? dto = id is null
                ? null
                : new PlayerIdentityDto(
                    EntityId: id.EntityId,
                    CharacterName: id.CharacterName,
                    ClassId: id.ClassId,
                    ClassName: id.ClassName,
                    AscendancyId: id.AscendancyId,
                    AscendancyName: id.AscendancyName,
                    Level: id.Level,
                    Experience: id.Experience,
                    IsDead: id.IsDead,
                    AllocationKey: id.AllocationKey);
            _systemChannel.Send(new PlayerIdentityResponseDto(query.RequestId, dto), MsgPlayerIdentityResponse);
        });
    }

    private void HandleQueryActorSkills(QueryActorSkillsDto query)
    {
        if (string.IsNullOrWhiteSpace(query.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            ActorSkillsSnapshot? snap = _player?.GetActorSkills(query.EntityId);
            ActorSkillsDto? dto = null;
            if (snap is not null)
            {
                var skills = new ActorSkillDto[snap.Skills.Count];
                for (int i = 0; i < snap.Skills.Count; i++)
                {
                    ActorSkillInfo s = snap.Skills[i];
                    int remainingUses = Math.Max(0, s.MaxUses - s.ActiveUses);
                    skills[i] = new ActorSkillDto(
                        SkillId: s.SkillId,
                        InternalName: s.InternalId,
                        DisplayName: s.InternalId,
                        IsOnCooldown: s.IsOnCooldown,
                        CooldownRemaining: s.NextChargeRemainingSeconds,
                        UsesRemaining: remainingUses,
                        MaxUses: s.MaxUses,
                        VaalSouls: checked((int)s.VaalSoulsCurrent),
                        VaalSoulsRequired: checked((int)s.VaalSoulsCapacity),
                        ManaCost: 0,
                        CanBeUsed: !s.IsOnCooldown && (!s.IsVaal || s.VaalSoulsCurrent >= s.VaalSoulsCapacity));
                }

                var deployedIds = new uint[snap.DeployedObjects.Count];
                for (int i = 0; i < snap.DeployedObjects.Count; i++)
                {
                    deployedIds[i] = snap.DeployedObjects[i].EntityId;
                }

                dto = new ActorSkillsDto(
                    EntityId: snap.EntityId,
                    CurrentActionId: snap.State.CurrentSkillId,
                    TargetEntityId: snap.State.TargetEntityId,
                    CurrentAnimation: snap.State.CurrentAnimationId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Skills: skills,
                    DeployedObjectIds: deployedIds);
            }

            _systemChannel.Send(new ActorSkillsResponseDto(query.RequestId, dto), MsgActorSkillsResponse);
        });
    }

    private void HandleQueryTerrainGrid(QueryTerrainGridDto query)
    {
        if (string.IsNullOrWhiteSpace(query.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            TerrainGridSnapshot? grid = _terrain?.GetTerrainGrid(query.IncludeMinimapIcons, includeProjectileLayer: false);
            TerrainGridDto? dto = null;
            if (grid is not null)
            {
                var icons = new MinimapIconDto[grid.MinimapIcons.Count];
                for (int i = 0; i < grid.MinimapIcons.Count; i++)
                {
                    MinimapIconInfo ic = grid.MinimapIcons[i];
                    icons[i] = new MinimapIconDto(
                        EntityId: ic.EntityId,
                        IconName: ic.IconId,
                        GridX: ic.GridX,
                        GridY: ic.GridY,
                        IsVisible: !ic.IsHidden,
                        IsHide: ic.IsHidden);
                }

                dto = new TerrainGridDto(
                    AreaId: grid.AreaId,
                    TileHash: grid.Info.TileHash,
                    Width: grid.Info.Width,
                    Height: grid.Info.Height,
                    WalkabilityBytes: grid.Layer0WalkabilityBytes,
                    MinimapIcons: icons);
            }

            _systemChannel.Send(new TerrainGridResponseDto(query.RequestId, dto), MsgTerrainGridResponse);
        });
    }

    private void HandleQueryAllocatedPassives(QueryAllocatedPassivesDto query)
    {
        if (string.IsNullOrWhiteSpace(query.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            AllocatedPassivesSnapshot snap = _passiveTree?.GetAllocatedPassives(query.AtlasTree, includeClusters: true)
                ?? new AllocatedPassivesSnapshot(query.AtlasTree, new PassiveTreeStateInfo(query.AtlasTree, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), []);
            var dto = new PassiveTreeDto(
                IsAtlasTree: snap.IsAtlasTree,
                AllocatedNodeIds: snap.AllocatedNodeIds,
                UnspentPoints: snap.State.UnspentPoints,
                AscendancyPoints: snap.State.UnspentAscendancyPoints);
            _systemChannel.Send(new AllocatedPassivesResponseDto(query.RequestId, dto), MsgAllocatedPassivesResponse);
        });
    }

    private void HandleQueryHoveredWorldEntity(QueryHoveredWorldEntityDto query)
    {
        if (string.IsNullOrWhiteSpace(query.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            WorldEntitySnapshot? hovered = _world?.GetHoveredWorldEntity();
            WorldEntitySnapshotDto? dto = hovered is null ? null : MapWorldEntity(hovered);
            _systemChannel.Send(new HoveredWorldEntityResponseDto(query.RequestId, dto), MsgHoveredWorldEntityResponse);
        });
    }

    private void HandleCloseAllPanels(CloseAllPanelsDto _)
    {
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            _screens.CloseAllPanels();
        });
    }

    private void HandleSetPlayerLifecycleSubscription(SetSubscriptionDto cmd)
    {
        if (_player is null) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            bool attach = false;
            bool detach = false;
            lock (_gate)
            {
                if (cmd.Enabled)
                {
                    if (_playerLifecycleSubRefCount == 0) attach = true;
                    _playerLifecycleSubRefCount++;
                }
                else if (_playerLifecycleSubRefCount > 0)
                {
                    _playerLifecycleSubRefCount--;
                    if (_playerLifecycleSubRefCount == 0) detach = true;
                }
            }

            if (attach)
            {
                _player.PlayerDied += OnPlayerDied;
                _player.PlayerRespawned += OnPlayerRespawned;
            }
            else if (detach)
            {
                _player.PlayerDied -= OnPlayerDied;
                _player.PlayerRespawned -= OnPlayerRespawned;
            }
        });
    }

    private void HandleSetEntityLifecycleSubscription(SetSubscriptionDto cmd)
    {
        if (_world is null) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            bool attach = false;
            bool detach = false;
            lock (_gate)
            {
                if (cmd.Enabled)
                {
                    if (_entityLifecycleSubRefCount == 0) attach = true;
                    _entityLifecycleSubRefCount++;
                }
                else if (_entityLifecycleSubRefCount > 0)
                {
                    _entityLifecycleSubRefCount--;
                    if (_entityLifecycleSubRefCount == 0) detach = true;
                }
            }

            if (attach)
            {
                _world.EntitySpawned += OnEntitySpawned;
                _world.EntityRemoved += OnEntityRemoved;
            }
            else if (detach)
            {
                _world.EntitySpawned -= OnEntitySpawned;
                _world.EntityRemoved -= OnEntityRemoved;
            }
        });
    }

    private void OnPlayerDied(PlayerDiedEventArgs args)
    {
        if (IsDisposed()) return;
        _systemChannel.Send(
            new PlayerDiedEventDto(args.EntityId, args.AreaId, args.Position, args.KillerName, args.KillerEntityId),
            MsgPlayerDied);
    }

    private void OnPlayerRespawned(PlayerRespawnedEventArgs args)
    {
        if (IsDisposed()) return;
        _systemChannel.Send(
            new PlayerRespawnedEventDto(args.EntityId, args.AreaId, args.Position),
            MsgPlayerRespawned);
    }

    private void OnEntitySpawned(EntityLifecycleEventArgs args)
    {
        if (IsDisposed() || args.Snapshot is null) return;
        _systemChannel.Send(MapWorldEntity(args.Snapshot), MsgEntitySpawned);
    }

    private void OnEntityRemoved(EntityLifecycleEventArgs args)
    {
        if (IsDisposed()) return;
        _systemChannel.Send(
            new EntityRemovedEventDto(args.EntityId, args.Snapshot?.Kind ?? WorldEntityKind.None, args.Snapshot?.MetadataPath),
            MsgEntityRemoved);
    }

    // -------------------------------------------------------------------------
    // Phase 5 ItemFilter & Camera Handlers
    // -------------------------------------------------------------------------

    private void HandleListItemFilters(ListItemFiltersDto query)
    {
        if (string.IsNullOrWhiteSpace(query.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            IReadOnlyList<ItemFilterEntry> entries = _itemFilter?.ListInstalledFilters() ?? [];
            var dtos = new ItemFilterEntryDto[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                ItemFilterEntry e = entries[i];
                dtos[i] = new ItemFilterEntryDto(e.Name, e.Path, e.IsActive, e.IsOnline);
            }

            _systemChannel.Send(new ListItemFiltersResponseDto(query.RequestId, dtos), MsgListItemFiltersResponse);
        });
    }

    private void HandleSelectItemFilter(SelectItemFilterDto cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            bool ok = !string.IsNullOrWhiteSpace(cmd.FilterNameOrPath)
                && (_itemFilter?.SelectFilter(cmd.FilterNameOrPath) ?? false);
            _systemChannel.Send(new SelectItemFilterResponseDto(cmd.RequestId, ok), MsgSelectItemFilterResponse);
        });
    }

    private void HandleSetCameraRotation(SetCameraRotationDto cmd)
    {
        if (_camera is null) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            bool clearing = !cmd.ZRotationRadians.HasValue
                && !cmd.OffsetX.HasValue
                && !cmd.OffsetY.HasValue
                && !cmd.OffsetZ.HasValue;
            lock (_gate)
            {
                _hasServerCameraOverrides = !clearing;
            }

            _camera.SetOverridesForOwner(
                ServerBridgeModOwner,
                clearing ? null : new CameraOverrides(cmd.ZRotationRadians, cmd.OffsetX, cmd.OffsetY, cmd.OffsetZ));
        });
    }

    private void HandleScreenToWorld(ScreenToWorldDto query)
    {
        if (string.IsNullOrWhiteSpace(query.RequestId)) return;
        RunOnGameThreadGuarded(() =>
        {
            if (IsDisposed()) return;
            WorldPosition3D pos = default;
            int gx = 0;
            int gy = 0;
            bool hit = _camera is not null && _camera.TryScreenToWorld(query.ScreenX, query.ScreenY, out pos, out gx, out gy);
            if (!hit)
            {
                pos = default;
                gx = 0;
                gy = 0;
            }

            _systemChannel.Send(new ScreenToWorldResponseDto(query.RequestId, hit, pos, gx, gy), MsgScreenToWorldResponse);
        });
    }

    // -------------------------------------------------------------------------
    // Mapping Helpers & Wire DTOs (100% aligned with ServerBridge 1.6.0)
    // -------------------------------------------------------------------------

    private static ItemDetailsDto MapItemDetails(ItemDetails d) =>
        new(
            ItemId: d.ItemId,
            InventoryId: d.InventoryId,
            GridX: d.GridX,
            GridY: d.GridY,
            Width: d.Width,
            Height: d.Height,
            MetadataPath: d.MetadataPath,
            BaseName: d.BaseName,
            DisplayName: string.IsNullOrEmpty(d.ItemName) ? null : d.ItemName,
            Rarity: d.Rarity,
            IsIdentified: d.IsIdentified,
            IsCorrupted: d.IsCorrupted,
            ItemLevel: d.ItemLevel,
            RequiredLevel: d.RequiredLevel,
            ItemClassId: 0u,
            StackSize: d.StackSize,
            MaxStackSize: d.MaxStackSize,
            Quality: d.Quality,
            IsMirrored: d.IsMirrored,
            IsSplit: d.IsSplit,
            IsSynthesised: d.IsSynthesised,
            IsFractured: d.IsFractured,
            IsFoil: d.IsFoil,
            IsAccountBound: d.IsAccountBound,
            Influences: d.InfluenceNames,
            ImplicitMods: MapModDtos(d.ImplicitMods),
            ExplicitMods: MapModDtos(d.ExplicitMods),
            CraftedMods: MapModDtos(d.CraftedMods),
            FracturedMods: MapModDtos(d.FracturedMods),
            EnchantMods: MapModDtos(d.EnchantMods),
            ScourgeMods: MapModDtos(d.ScourgeMods),
            Sockets: MapSocketDtos(d.Sockets),
            GemLevel: d.GemLevel,
            GemExperience: d.GemExperience,
            MapTier: d.MapTier,
            Armour: d.Armour,
            Evasion: d.Evasion,
            EnergyShield: d.EnergyShield,
            Ward: d.Ward,
            PhysicalDamageMin: d.PhysicalDamageMin,
            PhysicalDamageMax: d.PhysicalDamageMax,
            AttacksPerSecond: d.AttacksPerSecond,
            CriticalStrikeChance: d.CriticalStrikeChance);

    private static ItemModEntryDto[] MapModDtos(IReadOnlyList<ItemModInfo> mods)
    {
        if (mods.Count == 0) return [];
        var arr = new ItemModEntryDto[mods.Count];
        for (int i = 0; i < mods.Count; i++)
        {
            ItemModInfo m = mods[i];
            arr[i] = new ItemModEntryDto(
                ModId: m.Id,
                DisplayName: m.Name,
                Values: m.Values,
                Tier: 0,
                IsPrefix: m.GenerationType == 1,
                IsSuffix: m.GenerationType == 2);
        }

        return arr;
    }

    private static ItemSocketDto[] MapSocketDtos(ItemSocketsInfo sockets)
    {
        if (sockets.Sockets.Count == 0) return [];
        var arr = new ItemSocketDto[sockets.Sockets.Count];
        for (int i = 0; i < sockets.Sockets.Count; i++)
        {
            ItemSocketInfo s = sockets.Sockets[i];
            SocketedGemDto? gemDto = s.Gem is null
                ? null
                : new SocketedGemDto(
                    MetadataPath: s.Gem.MetadataPath,
                    BaseName: string.IsNullOrEmpty(s.Gem.BaseName) ? s.Gem.ItemName : s.Gem.BaseName,
                    Level: s.Gem.GemLevel,
                    Quality: s.Gem.Quality,
                    Experience: s.Gem.GemExperience,
                    IsVaal: (s.Gem.GemFlags & 0x02) != 0,
                    IsSupport: (s.Gem.GemFlags & 0x01) != 0);
            arr[i] = new ItemSocketDto(s.Group, s.ColorCode, gemDto);
        }

        return arr;
    }

    private sealed record QueryInventoryItemsDto(string RequestId, uint InventoryId);
    private sealed record InventoryItemDto(
        uint ItemId, uint InventoryId, int GridX, int GridY, int Width, int Height,
        string MetadataPath, string BaseName, string? DisplayName, uint StackSize, uint MaxStackSize,
        ItemRarity Rarity, bool IsIdentified, bool IsCorrupted, int ItemLevel, int RequiredLevel,
        uint ItemClassId, int Quality, int SocketCount, bool IsAccountBound, uint BaseHash32, ulong EntityHandle);
    private sealed record InventorySnapshotDto(uint InventoryId, int Width, int Height, IReadOnlyList<InventoryItemDto> Items);
    private sealed record InventoryItemsResponseDto(string RequestId, InventorySnapshotDto Snapshot);

    private sealed record QueryStashTabsDto(string RequestId, bool IncludeGuild = false);
    private sealed record StashTabsResponseDto(string RequestId, IReadOnlyList<StashTabInfo> Tabs);
    private sealed record SelectStashTabDto(string RequestId, int TabIndex, bool IsGuild = false);
    private sealed record SelectStashTabResponseDto(string RequestId, bool Succeeded);

    private sealed record QueryItemDetailsDto(string RequestId, uint InventoryId, uint ItemId);
    private sealed record ItemModEntryDto(string ModId, string DisplayName, IReadOnlyList<int> Values, int Tier, bool IsPrefix, bool IsSuffix);
    private sealed record SocketedGemDto(string MetadataPath, string BaseName, int Level, int Quality, uint Experience, bool IsVaal, bool IsSupport);
    private sealed record ItemSocketDto(int Group, string Color, SocketedGemDto? Gem);
    private sealed record ItemDetailsDto(
        uint ItemId, uint InventoryId, int GridX, int GridY, int Width, int Height,
        string MetadataPath, string BaseName, string? DisplayName, ItemRarity Rarity,
        bool IsIdentified, bool IsCorrupted, int ItemLevel, int RequiredLevel, uint ItemClassId,
        uint StackSize, uint MaxStackSize, int Quality, bool IsMirrored, bool IsSplit,
        bool IsSynthesised, bool IsFractured, bool IsFoil, bool IsAccountBound,
        IReadOnlyList<string> Influences,
        IReadOnlyList<ItemModEntryDto> ImplicitMods,
        IReadOnlyList<ItemModEntryDto> ExplicitMods,
        IReadOnlyList<ItemModEntryDto> CraftedMods,
        IReadOnlyList<ItemModEntryDto> FracturedMods,
        IReadOnlyList<ItemModEntryDto> EnchantMods,
        IReadOnlyList<ItemModEntryDto> ScourgeMods,
        IReadOnlyList<ItemSocketDto> Sockets,
        int GemLevel, uint GemExperience, int MapTier,
        int Armour, int Evasion, int EnergyShield, int Ward,
        int PhysicalDamageMin, int PhysicalDamageMax, float AttacksPerSecond, float CriticalStrikeChance);
    private sealed record ItemDetailsResponseDto(string RequestId, ItemDetailsDto? Item);

    private sealed record QueryEntityBuffsDto(string RequestId, uint EntityId = 0);
    private sealed record BuffSnapshotDto(string BuffId, string DisplayName, int Stacks, int Charges, float Duration, float TimeLeft, uint SourceEntityId, bool IsDebuff, bool IsFlask);
    private sealed record EntityBuffsResponseDto(string RequestId, uint EntityId, IReadOnlyList<BuffSnapshotDto> Buffs);

    private sealed record QueryPlayerIdentityDto(string RequestId, uint EntityId = 0);
    private sealed record PlayerIdentityDto(uint EntityId, string CharacterName, int ClassId, string ClassName, int AscendancyId, string AscendancyName, int Level, ulong Experience, bool IsDead, uint AllocationKey);
    private sealed record PlayerIdentityResponseDto(string RequestId, PlayerIdentityDto? Player);

    private sealed record QueryActorSkillsDto(string RequestId, uint EntityId = 0);
    private sealed record ActorSkillDto(ushort SkillId, string InternalName, string DisplayName, bool IsOnCooldown, float CooldownRemaining, int UsesRemaining, int MaxUses, int VaalSouls, int VaalSoulsRequired, int ManaCost, bool CanBeUsed);
    private sealed record ActorSkillsDto(uint EntityId, int CurrentActionId, uint TargetEntityId, string CurrentAnimation, IReadOnlyList<ActorSkillDto> Skills, IReadOnlyList<uint> DeployedObjectIds);
    private sealed record ActorSkillsResponseDto(string RequestId, ActorSkillsDto? Actor);

    private sealed record QueryTerrainGridDto(string RequestId, bool IncludeMinimapIcons = true);
    private sealed record MinimapIconDto(uint EntityId, string IconName, int GridX, int GridY, bool IsVisible, bool IsHide);
    private sealed record TerrainGridDto(string AreaId, uint TileHash, int Width, int Height, byte[] WalkabilityBytes, IReadOnlyList<MinimapIconDto> MinimapIcons);
    private sealed record TerrainGridResponseDto(string RequestId, TerrainGridDto? Terrain);

    private sealed record QueryAllocatedPassivesDto(string RequestId, bool AtlasTree = false);
    private sealed record PassiveTreeDto(bool IsAtlasTree, IReadOnlyList<ushort> AllocatedNodeIds, int UnspentPoints, int AscendancyPoints);
    private sealed record AllocatedPassivesResponseDto(string RequestId, PassiveTreeDto Tree);

    private sealed record QueryHoveredWorldEntityDto(string RequestId);
    private sealed record HoveredWorldEntityResponseDto(string RequestId, WorldEntitySnapshotDto? Entity);
    private sealed record CloseAllPanelsDto();
    private sealed record PlayerDiedEventDto(uint EntityId, string AreaId, WorldPosition3D Position, string? KillerName, uint KillerEntityId);
    private sealed record PlayerRespawnedEventDto(uint EntityId, string AreaId, WorldPosition3D Position);
    private sealed record EntityRemovedEventDto(uint EntityId, WorldEntityKind Kind, string? MetadataPath);

    private sealed record ListItemFiltersDto(string RequestId);
    private sealed record ItemFilterEntryDto(string Name, string Path, bool IsActive, bool IsOnline);
    private sealed record ListItemFiltersResponseDto(string RequestId, IReadOnlyList<ItemFilterEntryDto> Filters);
    private sealed record SelectItemFilterDto(string RequestId, string FilterNameOrPath);
    private sealed record SelectItemFilterResponseDto(string RequestId, bool Succeeded);
    private sealed record SetCameraRotationDto(float? ZRotationRadians, float? OffsetX = null, float? OffsetY = null, float? OffsetZ = null);
    private sealed record ScreenToWorldDto(string RequestId, float ScreenX, float ScreenY);
    private sealed record ScreenToWorldResponseDto(string RequestId, bool Hit, WorldPosition3D WorldPosition, int GridX, int GridY);
}
