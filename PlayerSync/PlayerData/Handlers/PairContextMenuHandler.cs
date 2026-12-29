using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using MareSynchronos.API.Data.Extensions;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using MareSynchronos.Services.Mediator;
using MareSynchronos.Services.Configuration;
using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.Utils;
using MareSynchronos.WebAPI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;


namespace MareSynchronos.PlayerData.Handlers
{
    public enum ContextMenuItemId
    {
        None = 0,
        OpenProfile,
        PausePair,
        PairData,
        InviteToSyncshell,
        AddToOverrides,
        ReapplyLastData,
        ChangePermissions,
        CyclePauseState,
    }

    public static class ContextMenuSettings
    {
        public static ContextMenuItemId[] Order { get; set; } = new ContextMenuItemId[6]
        {
        ContextMenuItemId.OpenProfile,
        ContextMenuItemId.PausePair,
        ContextMenuItemId.PairData,
        ContextMenuItemId.InviteToSyncshell,
        ContextMenuItemId.AddToOverrides,
        ContextMenuItemId.None
        };
        public static bool[] SPriority { get; set; } = new bool[6];
    }

    public class PairContextMenuHandler : DisposableMediatorSubscriberBase, IHostedService
    {
        private readonly IContextMenu _dalamudContextMenu;
        private readonly MareConfigService _configurationService;
        private readonly DalamudUtilService _dalamudUtilService;
        private readonly PairManager _pairManager;
        private readonly ApiController _apiController;
        private readonly PairInviteManager _inviteManager;
        private readonly PerformanceConfigurationManager _performanceConfigurationManager;
        private readonly IpcManager _ipcManager;
        private readonly IAddonLifecycle _addonLifecycle;
        private (string Title, int Y)? _pendingSubmenu;

        public PairContextMenuHandler(ILogger<PairContextMenuHandler> logger, MareMediator mediator, IContextMenu dalamudContextMenu,
            MareConfigService mareConfigService, DalamudUtilService dalamudUtilService, PairManager pairManager,
            ApiController apiController, PairInviteManager pairInviteManager, PerformanceConfigurationManager performanceConfigurationManager, IpcManager ipcManager, IAddonLifecycle addonLifecycle)
            : base(logger, mediator)
        {
            _dalamudContextMenu = dalamudContextMenu;
            _dalamudUtilService = dalamudUtilService;
            _configurationService = mareConfigService;
            _pairManager = pairManager;
            _apiController = apiController;
            _inviteManager = pairInviteManager;
            _performanceConfigurationManager = performanceConfigurationManager;
            _ipcManager = ipcManager;
            _addonLifecycle = addonLifecycle;
        }

        private string SelfUID => _apiController.UID;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Logger.LogDebug("Context Menu Handler started.");
            _dalamudContextMenu.OnMenuOpened += DalamudContextMenuOnOnOpenGameObjectContextMenu;
            _addonLifecycle.RegisterListener(AddonEvent.PostRefresh, "AddonContextSub", OnSubmenuRefreshed);

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Logger.LogDebug("Context Menu Handler stopped.");
            _dalamudContextMenu.OnMenuOpened -= DalamudContextMenuOnOnOpenGameObjectContextMenu;
            _addonLifecycle.UnregisterListener(OnSubmenuRefreshed);
            UnsubscribeAll();

            return Task.CompletedTask;
        }

        private void DalamudContextMenuOnOnOpenGameObjectContextMenu(IMenuOpenedArgs args)
        {
            _pendingSubmenu = null;
            if (args.MenuType == ContextMenuType.Inventory) return;
            if (!_configurationService.Current.EnableRightClickMenus) return;

            Logger.LogTrace("Addon called: {addon}", args.AddonName);

            if (string.Equals(args.AddonName, "ChatLog", StringComparison.OrdinalIgnoreCase))
                AddUserPairChatContextMenu(args);

            if (args.Target is not MenuTargetDefault target || target.TargetObjectId == 0)
            {

                return;
            }

            ulong targetId = target.TargetObjectId;
            var targetAddress = target.TargetObject?.Address ?? nint.Zero;
            var currentTargetPair = _pairManager.EnumerateVisiblePairs().SingleOrDefault(pair => targetAddress != nint.Zero ? pair.Address == targetAddress : pair.PlayerCharacterId == targetId);
            if (currentTargetPair != null)
            {
                AddContextMenu(currentTargetPair, args);
            }
        }

        private unsafe void OpenSubmenu(IMenuItemClickedArgs args, string title, IReadOnlyList<IMenuItem> items)
        {
            var input = UIInputData.Instance();
            _pendingSubmenu = input != null && !input->IsInputIdPressed(InputId.OK) && !input->IsInputIdPressed(InputId.PAD_OK) ? (title, input->CursorInputs.PositionY) : null;
            args.OpenSubmenu(title, items);
        }

        // this is all so we can reposition the submenu to where it makes more sense, perhaps we should PR Dalamud to add an override for positioning
        private unsafe void OnSubmenuRefreshed(AddonEvent type, AddonArgs args)
        {
            if (_pendingSubmenu is not { } pending || args is not AddonRefreshArgs { AtkValueCount: >= 9 } refresh || args.Addon.IsNull)
            {
                return;
            }

            var values = (AtkValue*)refresh.AtkValues;
            if (values == null || values[1].Type is not (AtkValueType.String or AtkValueType.ManagedString) || !string.Equals(values[1].String.ToString(), pending.Title, StringComparison.Ordinal))
            {
                return;
            }

            _pendingSubmenu = null;
            // The game sets the submenu position and size during refresh
            var stage = AtkStage.Instance();
            if (stage != null && stage->ScreenSize.Height > 0)
            {
                var addon = (AtkUnitBase*)args.Addon.Address;
                var list = addon->GetComponentListById(4);
                int targetY = pending.Y;
                if (list != null && list->OwnerNode != null && list->ItemHeight > 0)
                {
                    targetY -= (int)MathF.Round((list->OwnerNode->Y + list->ItemHeight / 2f) * addon->Scale);
                }

                int maxY = Math.Max(0, stage->ScreenSize.Height - (int)MathF.Ceiling(args.Addon.ScaledHeight));
                addon->SetY((short)Math.Clamp(targetY, 0, maxY));
            }
        }

        private void AddContextMenu(Pair pair, IMenuOpenedArgs args)
        {
            if (!pair.HasCachedPlayer || pair.IsPaused)
            {
                return;
            }

            if (pair.CanForceLoadAppearance)
            {
                args.AddMenuItem(new MenuItem()
                {
                    Name = new SeStringBuilder().AddText("Force load").Build(),
                    OnClicked = _ => pair.ForceLoadAppearance(),
                    UseDefaultPrefix = false,
                    PrefixChar = 'P',
                    PrefixColor = 530,
                });
            }

            for (int ss = 0; ss < _configurationService.Current.ContextMenuOrder.Length; ss++)
            {
                var itemS = _configurationService.Current.ContextMenuOrder[ss];
                if (itemS == ContextMenuItemId.None) continue;

                int pri = _configurationService.Current.SPriority[ss] ? -1 : 0;
                switch (itemS)
                {
                    case ContextMenuItemId.OpenProfile:
                        args.AddMenuItem(new MenuItem()
                        {
                            Name = new SeStringBuilder().AddText("Open Profile").Build(),
                            OnClicked = (a) => Mediator.Publish(new ProfileOpenStandaloneMessage(pair)),
                            UseDefaultPrefix = false,
                            PrefixChar = 'P',
                            PrefixColor = 530,
                            Priority = pri,
                            //Priority = -1, // you can move this to the top with -1
                        });
                        break;

                    case ContextMenuItemId.PairData:
                        args.AddMenuItem(new MenuItem()
                        {
                            Name = new SeStringBuilder().AddText("Pair Data").Build(),
                            OnClicked = (args) => DrawPairDataContenxtSubmenu(pair, args),
                            IsSubmenu = true,
                            UseDefaultPrefix = false,
                            PrefixChar = 'P',
                            PrefixColor = 530,
                            Priority = pri,
                        });
                        break;

                    case ContextMenuItemId.InviteToSyncshell:
                        args.AddMenuItem(new MenuItem()
                        {
                            Name = new SeStringBuilder().AddText("Invite to Syncshell").Build(),
                            OnClicked = (args) => DrawSyncshellInviteContenxtSubmenu(pair, args),
                            IsSubmenu = true,
                            UseDefaultPrefix = false,
                            PrefixChar = 'P',
                            PrefixColor = 530,
                            Priority = pri,
                        });
                        break;

                    case ContextMenuItemId.AddToOverrides:
                        args.AddMenuItem(new MenuItem()
                        {
                            Name = new SeStringBuilder().AddText("Add to Overrides").Build(),
                            OnClicked = (args) => DrawAddToOverridesContextSubmenu(pair, args),
                            IsSubmenu = true,
                            UseDefaultPrefix = false,
                            PrefixChar = 'P',
                            PrefixColor = 530,
                            Priority = pri,
                        });
                        break;

                    case ContextMenuItemId.PausePair:
                        args.AddMenuItem(new MenuItem()
                        {
                            Name = new SeStringBuilder().AddText($"Pause {pair.UserData.AliasOrUID}").Build(),
                            OnClicked = (args) => DrawPairPauseSubmenu(pair, args),
                            IsSubmenu = true,
                            UseDefaultPrefix = false,
                            PrefixChar = 'P',
                            PrefixColor = 17,
                            Priority = pri,
                        });
                        break;

                    case ContextMenuItemId.ReapplyLastData:
                        args.AddMenuItem(new MenuItem()
                        {
                            Name = new SeStringBuilder().AddText("Reapply Last Data").Build(),
                            OnClicked = (a) => pair.ReapplyCachedData(forced: true),
                            UseDefaultPrefix = false,
                            PrefixChar = 'P',
                            PrefixColor = 530,
                            Priority = pri,
                        });
                        break;

                    case ContextMenuItemId.ChangePermissions:
                        args.AddMenuItem(new MenuItem()
                        {
                            Name = new SeStringBuilder().AddText("Change Permissions").Build(),
                            OnClicked = (a) => Mediator.Publish(new OpenPermissionWindow(pair)),
                            UseDefaultPrefix = false,
                            PrefixChar = 'P',
                            PrefixColor = 530,
                            Priority = pri,
                        });
                        break;

                    case ContextMenuItemId.CyclePauseState:
                        args.AddMenuItem(new MenuItem()
                        {
                            Name = new SeStringBuilder().AddText("Cycle Pause State").Build(),
                            OnClicked = (a) => Mediator.Publish(new CyclePauseMessage(pair.UserData)),
                            UseDefaultPrefix = false,
                            PrefixChar = 'P',
                            PrefixColor = 530,
                            Priority = pri,
                        });
                        break;
                }
            }
        }

        private void DrawPairDataContenxtSubmenu(Pair pair, IMenuItemClickedArgs clickedArgs)
        {
            var menuItems = new List<MenuItem>();
            if (_ipcManager.Tweaks.MenuAction is { } action)
            {
                menuItems.Add(new MenuItem
                {
                    Name = new SeStringBuilder().AddText(action.LabelFor(pair.UserData.UID)).Build(),
                    OnClicked = _ => _ipcManager.Tweaks.InvokePairAction(action, pair.UserData.UID)
                });
            }

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Reapply Last Data").Build(),
                OnClicked = (a) => pair.ReapplyCachedData(forced: true)
            });

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Change Permissions").Build(),
                OnClicked = (a) => Mediator.Publish(new OpenPermissionWindow(pair))
            });

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Cycle Pause State").Build(),
                OnClicked = (a) => Mediator.Publish(new CyclePauseMessage(pair.UserData)),
            });

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Return").Build(),
                IsReturn = true,
                OnClicked = _ => _dalamudUtilService.OpenContextMenu(clickedArgs.AgentPtr)
            });

            OpenSubmenu(clickedArgs, "PlayerSync Pair Data", menuItems);
        }

        private void DrawSyncshellInviteContenxtSubmenu(Pair pair, IMenuItemClickedArgs clickedArgs)
        {
            var menuItems = new List<MenuItem>();

            var maxPairs = _apiController.ServerInfo.MaxGroupUserCount - 1;

            var pairCountsByGroupId = _pairManager.PairsWithGroups
                .SelectMany(pairGroups => pairGroups.Value.Select(group => group.GID))
                .GroupBy(gid => gid, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(grouping => grouping.Key, grouping => grouping.Count(), StringComparer.OrdinalIgnoreCase);

            var syncshellsOwnerOrMod = _pairManager.Groups
                .Where(group => group.Value.GroupUserInfo.IsModerator() || group.Value.OwnerUID == SelfUID);

            var openSyncshells = _pairManager.Groups
                .Where(group => 
                (group.Value.PublicData.KnownPasswordless || group.Value.GroupPermissions.IsEnableGuestMode()) 
                && !group.Value.GroupPermissions.IsDisableInvites());

            var sharedSyncshellIds = _pairManager.PairsWithGroups
                .Where(pairGroup => pairGroup.Key.UserData.UID == pair.UserData.UID)
                .SelectMany(pairGroup => pairGroup.Value.Select(group => group.GID))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var finalSyncshells = syncshellsOwnerOrMod
                .Concat(openSyncshells)
                .DistinctBy(group => group.Key.GID, StringComparer.OrdinalIgnoreCase)
                .Where(group => !sharedSyncshellIds.Contains(group.Key.GID))
                .Where(group => !pairCountsByGroupId.TryGetValue(group.Key.GID, out var count) || count < maxPairs)
                .OrderBy(group => group.Key.GID)
                .ToList();

            if (finalSyncshells.Count == 0)
            {
                menuItems.Add(new MenuItem()
                {
                    Name = new SeStringBuilder().AddText("No Syncshells with invite access").Build(),
                    IsEnabled = false
                });
            }
            else
            {
                foreach (var syncshell in finalSyncshells)
                {
                    var shell = syncshell.Value.Group;
                    var alias = String.IsNullOrWhiteSpace(shell.Alias) ? "" : $" ({shell.Alias})";
                    menuItems.Add(new MenuItem()
                    {
                        Name = new SeStringBuilder().AddText($"{shell.GID}{alias}").Build(),
                        OnClicked = _ => _inviteManager.SendGroupInvite(new(syncshell.Key, pair.UserData))
                    });
                }
            }

            menuItems.Add(new MenuItem()
                {
                    Name = new SeStringBuilder().AddText("Return").Build(),
                    IsReturn = true,
                    OnClicked = _ => _dalamudUtilService.OpenContextMenu(clickedArgs.AgentPtr)
                });

            OpenSubmenu(clickedArgs, "Invite to Syncshell", menuItems);
        }

        private void DrawAddToOverridesContextSubmenu(Pair pair, IMenuItemClickedArgs clickedArgs)
        {
            var user = pair.UserData;
            var menuItems = new List<MenuItem>();
            foreach (var (list, label) in PerformanceConfigurationManager.OverrideMenuItems)
            {
                menuItems.Add(new MenuItem
                {
                    Name = new SeStringBuilder().AddText(label).Build(),
                    IsEnabled = !_performanceConfigurationManager.HasOverride(list, user),
                    OnClicked = _ => _performanceConfigurationManager.AddOverrideFromMenu(list, pair)
                });
            }

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Return").Build(),
                IsReturn = true,
                OnClicked = _ => _dalamudUtilService.OpenContextMenu(clickedArgs.AgentPtr)
            });

            OpenSubmenu(clickedArgs, "Add to Overrides", menuItems);
        }

        private void DrawPairPauseSubmenu(Pair pair, IMenuItemClickedArgs clickedArgs)
        {
            var menuItems = new List<MenuItem>();

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Pause").Build(),
                OnClicked = (a) => Mediator.Publish(new PauseMessage(pair.UserData, PauseReason.Manual, PauseDuration.Indefinitely)),
                UseDefaultPrefix = false,
            });

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Pause for 30 minutes").Build(),
                OnClicked = (a) => Mediator.Publish(new PauseMessage(pair.UserData, PauseReason.Manual, PauseDuration.ThirtyMinutes)),
                UseDefaultPrefix = false,
            });

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Pause for 4 hours").Build(),
                OnClicked = (a) => Mediator.Publish(new PauseMessage(pair.UserData, PauseReason.Manual, PauseDuration.FourHours)),
                UseDefaultPrefix = false,
            });

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Pause for 8 hours").Build(),
                OnClicked = (a) => Mediator.Publish(new PauseMessage(pair.UserData, PauseReason.Manual, PauseDuration.EightHours)),
                UseDefaultPrefix = false,
            });

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Keep paused (set sticky)").Build(),
                OnClicked = (a) => Mediator.Publish(new PauseMessage(pair.UserData, PauseReason.Permanent, PauseDuration.Indefinitely)),
                UseDefaultPrefix = false,
            });

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Add to Blocklist").Build(),
                OnClicked = (a) => Mediator.Publish(new OpenBlockUserPopupMessage(pair.UserData)),
                UseDefaultPrefix = false,
                PrefixChar = 'X',
                PrefixColor = 17,
            });

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Return").Build(),
                IsReturn = true,
                OnClicked = _ => _dalamudUtilService.OpenContextMenu(clickedArgs.AgentPtr)
            });

            OpenSubmenu(clickedArgs, $"Pair {pair.UserData.AliasOrUID}", menuItems);
        }

        private void AddUserPairChatContextMenu(IMenuOpenedArgs args)
        {
            if (args.Target is not MenuTargetDefault target)
                return;

            var cid = target.TargetContentId.ToString().GetHash256();

            if (!_pairManager.TryGetPairByIdent(cid, out var pair) || pair == null || pair.IsPaused) return;

            args.AddMenuItem(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Send Lifestream Location Invite").Build(),
                OnClicked = (args) => DrawLifestreamInviteSubmenu(pair, args),
                UseDefaultPrefix = false,
                IsSubmenu = true,
                PrefixChar = 'P',
                PrefixColor = 530,
            });
        }

        private void DrawLifestreamInviteSubmenu(Pair pair, IMenuItemClickedArgs clickedArgs)
        {
            var menuItems = new List<MenuItem>();

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Use Current Location").Build(),
                OnClicked = _ => _apiController.SendLifestreamInviteToPair(pair)
            });

            var folders = _ipcManager.Lifestream.GetAddressBookEntriesWithFolders();

            Logger.LogTrace("{service} Address Book Folders: {folders}",
                nameof(DrawLifestreamInviteSubmenu), folders);

            // get default book first - "Default Book" is Lifestream's Default Address book. Anything outside of this will show up in a folder. And technically Default Book is already a folder. We are just handling it first. 
            folders.TryGetValue("Default Book", out var defaultBookEntries);

            if (defaultBookEntries != null)
            {
                List<AddressBookEntry> sortedRoot = defaultBookEntries
                    .OrderBy(e => string.IsNullOrWhiteSpace(e.Name) ? 1 : 0)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(e => e.World)
                    .ToList();

                foreach (var entry in sortedRoot)
                {
                    var addressName = _ipcManager.Lifestream.GetAddressBookEntryTextWithName(entry);

                    menuItems.Add(new MenuItem()
                    {
                        Name = new SeStringBuilder().AddText(addressName).Build(),
                        OnClicked = _ => _apiController.SendLifestreamInviteToPair(pair, entry)
                    });
                }
            }

            // Folders
            foreach (var folder in folders.OrderBy(f => f.Key))
            {
                //skip default book, already done. 
                if (folder.Key.Equals("Default Book", StringComparison.OrdinalIgnoreCase)) continue;
                //skip if no folders
                if (folder.Value.Count == 0) continue;

                var folderItems = new List<MenuItem>();

                List<AddressBookEntry> sortedFolder = folder.Value
                    .OrderBy(e => string.IsNullOrWhiteSpace(e.Name) ? 1 : 0)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(e => e.World)
                    .ToList();

                foreach (var entry in sortedFolder)
                {
                    var addressName = _ipcManager.Lifestream.GetAddressBookEntryTextWithName(entry);

                    folderItems.Add(new MenuItem()
                    {
                        Name = new SeStringBuilder().AddText(addressName).Build(),
                        OnClicked = _ => _apiController.SendLifestreamInviteToPair(pair, entry)
                    });
                }

                folderItems.Add(new MenuItem()
                {
                    Name = new SeStringBuilder().AddText("Return").Build(),
                    IsReturn = true,
                    OnClicked = _ => _dalamudUtilService.OpenContextMenu(clickedArgs.AgentPtr)
                });

                menuItems.Add(new MenuItem()
                {
                    Name = new SeStringBuilder().AddText(folder.Key).Build(),
                    IsSubmenu = true,
                    OnClicked = args => OpenSubmenu(args, folder.Key, folderItems)
                });
            }

            menuItems.Add(new MenuItem()
            {
                Name = new SeStringBuilder().AddText("Return").Build(),
                IsReturn = true,
                OnClicked = _ => _dalamudUtilService.OpenContextMenu(clickedArgs.AgentPtr)
            });

            OpenSubmenu(clickedArgs, "Lifestream Address Book", menuItems);
        }
    }
}