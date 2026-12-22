using MareSynchronos.MareConfiguration.Models;
using MareSynchronos.UI;
using Microsoft.Extensions.Logging;
using MareSynchronos.PlayerData.Handlers;
using MareSynchronos.Services.Models;
using System.Text.Json.Serialization;

namespace MareSynchronos.MareConfiguration.Configurations;

[Serializable]
public class MareConfig : IMareConfiguration
{
    public bool AcceptedAgreement { get; set; } = false;
    public string CacheFolder { get; set; } = string.Empty;
    public bool DisableOptionalPluginWarnings { get; set; } = false;
    public bool SendCharacterSelectNameNotifications { get; set; } = false;
    public bool DisableCharacterSelectNameNotifications { get; set; } = false;
    public bool IncludeTemporaryPenumbraSettings { get; set; } = true;
    public bool PreventGameCullingOfDirectPairs { get; set; } = true;
    public bool UseExperimentalRedrawHandler { get; set; } = true;
    public bool UseExperimentalAudio { get; set; } = true;
    public bool DebugDisableExperimentalAudioHooks { get; set; } = false;
    public bool DebugDisableExperimentalRedrawHooks { get; set; } = false;
    [JsonIgnore]
    public bool ExperimentalRedrawEnabled => UseExperimentalRedrawHandler && !DebugDisableExperimentalRedrawHooks;
    [JsonIgnore]
    public bool ExperimentalAudioEnabled => UseExperimentalAudio && ExperimentalRedrawEnabled && !DebugDisableExperimentalAudioHooks;
    [JsonIgnore]
    public bool ExperimentalAudioHooksDisabled => DebugDisableExperimentalAudioHooks || DebugDisableExperimentalRedrawHooks;
    public bool AutoPlaySongOnTrackSelection { get; set; } = false;
    public bool DisableDjVisualEffects { get; set; } = false;
    public bool MuteSyncDjAudio { get; set; } = false;
    public bool ShowPairingRequestNotification { get; set; } = true;
    public bool ShowAvailableBroadcastsNotification { get; set; } = true;
    public bool EnableDtrEntry { get; set; } = false;
    public bool ShowUidInDtrTooltip { get; set; } = true;
    public bool PreferNoteInDtrTooltip { get; set; } = false;
    public bool UseColorsInDtr { get; set; } = true;
    public SeStringTextColors DtrColorsDefault { get; set; } = default;
    public SeStringTextColors DtrColorsNotConnected { get; set; } = new(Glow: 0x0428FFu);
    public SeStringTextColors DtrColorsPairsInRange { get; set; } = new(Glow: 0xFFBA47u);
    public SeStringTextColors DtrColorsBroadcasting { get; set; } = new(Glow: 0x5CB027u);
    public bool EnableRightClickMenus { get; set; } = true;
    public NotificationLocation ErrorNotification { get; set; } = NotificationLocation.Both;
    public string ExportFolder { get; set; } = string.Empty;
    public bool FileScanPaused { get; set; } = false;
    public NotificationLocation InfoNotification { get; set; } = NotificationLocation.Both;
    public bool InitialScanComplete { get; set; } = false;
    public LogLevel LogLevel { get; set; } = LogLevel.Information;
    public bool LogPerformance { get; set; } = false;
    public double MaxLocalCacheInGiB { get; set; } = 40;
    public bool OpenGposeImportOnGposeStart { get; set; } = false;
    public bool OpenPopupOnAdd { get; set; } = true;
    public bool OpenPopupOnPause { get; set; } = true;
    public bool AddNotesForTimedPauses { get; set; } = false;
    public int ParallelDownloads { get; set; } = 15;
    public int DownloadSpeedLimitInBytes { get; set; } = 0;
    public DownloadSpeeds DownloadSpeedType { get; set; } = DownloadSpeeds.MBps;
    public int ParallelUploads { get; set; } = 5;
    public bool PreferNotesOverNamesForVisible { get; set; } = false;
    public float ProfileDelay { get; set; } = 1.5f;
    public bool ProfilePopoutRight { get; set; } = false;
    public bool ProfilesAllowNsfw { get; set; } = false;
    public bool ProfileSkipNsfwWarning { get; set; } = false;
    public bool ProfilesShow { get; set; } = true;
    public bool ShowSyncshellUsersInVisible { get; set; } = true;
    public bool ShowCharacterNameInsteadOfNotesForVisible { get; set; } = false;
    public bool ShowOfflineUsersSeparately { get; set; } = true;
    public bool ShowSyncshellOfflineUsersSeparately { get; set; } = true;
    public bool GroupUpSyncshells { get; set; } = true;
    public bool ShowOnlineNotifications { get; set; } = false;
    public bool ShowOnlineNotificationsOnlyForIndividualPairs { get; set; } = true;
    public bool ShowOnlineNotificationsOnlyForNamedPairs { get; set; } = false;
    public bool ShowTransferBars { get; set; } = true;
    public bool ShowTransferWindow { get; set; } = false;
    public bool ShowUploading { get; set; } = true;
    public bool ShowUploadingBigText { get; set; } = true;
    public bool ShowVisibleUsersSeparately { get; set; } = true;
    public int TimeSpanBetweenScansInSeconds { get; set; } = 30;
    public int TransferBarsHeight { get; set; } = 12;
    public bool TransferBarsShowText { get; set; } = true;
    public int TransferBarsWidth { get; set; } = 250;
    public bool UseCompactor { get; set; } = false;
    public bool EnableSkeletonMappingFix { get; set; } = true;
    public bool EnableAnimationBindGuard { get; set; } = true;
    public bool EnableAnimationQueueGuard { get; set; } = true;
    public bool EnableShaderBufferGuard { get; set; } = true;
    public bool EnableVfxPoolGuard { get; set; } = true;
    public bool DebugStopWhining { get; set; } = false;
    public bool DebugThrottleUploads { get; set; } = false;
    public bool AutoPopulateEmptyNotesFromCharaName { get; set; } = false;
    public int Version { get; set; } = 1;
    public NotificationLocation WarningNotification { get; set; } = NotificationLocation.Both;
    public bool UseFocusTarget { get; set; } = false;
    public bool ListenForBroadcasts { get; set; } = true;
    public string LastSeenVersion { get; set; } = string.Empty;
    public bool NewUI { get; set; } = true;
    public bool ShowUIOnPluginLoad { get; set; } = false;
    public bool ShowSyncConflictNotifications { get; set; } = true;
    public bool ShowAnalysisOnCompactUi {  get; set; } = true;
    public bool ShowAnalysisCompactUiBottom { get; set; } = false;
    public bool ShowAnalysisCompactUiColor {  get; set; } = true;
    public bool ShowCompactStats { get; set; } = true;
    public bool FilterAnimations { get; set; } = false;
    public bool FilterModdedTeleports { get; set; } = false;
    public bool FilterSounds { get; set; } = false;
    public bool FilterVfx { get; set; } = false;
    public bool FilterMods { get; set; } = false;
    public bool FilterMinionsAndMounts { get; set; } = false;
    public bool FilterPets { get; set; } = false;
    public bool DoFilteringBidirectionDirectPairs { get; set; } = true;
    public bool OverrideCdnTimeZone { get; set; } = false;
    public string OverrideCdnTimeZoneId { get; set; } = string.Empty;
    public bool IgnoreWarningOverrideCdnTimeZone { get; set; } = false;
    public bool ShowSoundSourceIndicator { get; set; } = true;
    public bool ShowPairedIndicator { get; set; } = false;
    public bool ShowPermsInsteadOfFCTags { get; set; } = false;
    public SeStringTextColors PermsColorsEnabled { get; set; } = new(Foreground: 0x00FF00u, Glow: 0x010101u);
    public SeStringTextColors PermsColorsDisabled { get; set; } = new(Foreground: 0x0000FFu, Glow: 0x010101u);
    public bool ShowNameHighlights { get; set; } = false;
    public bool IncludeFriendHighlights { get; set; } = false;
    public bool HighlightNamesWhileInDungeons { get; set; } = true;
    public bool HighlightNamesWhileInPvP { get; set; } = true;
    public SeStringTextColors NameHighlightColor { get; set; } = new(Foreground: 0xBDD671u, Glow: 0x37501Du);
    public bool MysterySetting {  get; set; } = false;
    public bool InitialSetupOptions { get; set; } = false;
    public bool FirstTimeSetupComplete { get; set; } = false;
    public bool DisableSyncDuringDuty { get; set; } = false;
    public bool DisableSyncDuringPvP { get; set; } = false;
    public bool DebugDisableSoundIndicators { get; set; } = false;
    public ContextMenuItemId[] ContextMenuOrder { get; set; } = new ContextMenuItemId[5]
    {
        ContextMenuItemId.OpenProfile,
        ContextMenuItemId.PairData,
        ContextMenuItemId.InviteToSyncshell,
        ContextMenuItemId.AddToOverrides,
        ContextMenuItemId.PausePair
    };
    public bool[] SPriority { get; set; } = new bool[5];
    public bool ShowProfileIconByNames { get; set; } = true;
    public bool ShowVfxIconInUiList { get; set; } = true;
    public bool ShowSfxIconInUiList { get; set; } = true;
    public bool TargetPairsOnHover { get; set; } = true;
    public TargetType OnHoverTargetType { get; set; } = TargetType.FocusTarget;
    public bool EnableValidationChecks { get; set; } = true;
    public bool EnableColorWaveNotification { get; set; } = true;
    public NotificationLocation PairRequestNotification { get; set; } = NotificationLocation.Both;
    public NotificationLocation TokenRefreshNotification { get; set; } = NotificationLocation.Chat;
    public bool LifestreamInvitesDirectPairsOnly { get; set; } = false;
    public string LastPreloadMod { get; set; } = string.Empty;
    public bool NoPauseSubmenuForPairsOnMainUi { get; set; } = false;
    public bool ShowFileUnableToSyncNotification { get; set; } = true;
    public int MaxConcurrentApplications { get; set; } = 10;
    public bool DisableIdleCheck { get; set; } = false;
    public bool AutoPauseDataApplicationWhenPerforming {  get; set; } = true;
    public int MaxUploadTimeMinutes { get; set; } = 10;
    public bool DataHasBeenMigratedToNewDb { get; set; } = false;
    public bool ColorCodeDirectPairNames { get; set; } = true;
    public SeStringTextColors DirectPairNameColor { get; set; } = new(Foreground: 0x00AA00FFu);
}
