
namespace PlayerSync.Api;

public interface IPlayerSyncApi
{
    //
    // Ipc Properties
    // These property values do not change during the PlayerSync plugin lifecycle
    // The maximum number of pairs you can send to in one IPC call is 100
    //

    /// <summary>The PlayerSync IPC API version. Major versions are breaking, minor version are non-breaking changes or functional additions.</summary>
    (uint Major, uint Minor) Version { get; }

    /// <summary>The maximum payload size in UTF8 encoded bytes.</summary>
    int MaxPayloadSize { get; }

    /// <summary>The rate limit time to wait before sending another message/state update via IPC. This is per Plugin, Id, DataType (state, message)</summary>
    int SendRateLimitMs { get; }

    //
    // Custom State
    // Useful for when you want to push a state to visible pairs around you, for example a social plugin with a self state of "Looking to chat"
    // PlayerSync will automatically push this state to new visible pairs, and all visible pairs on change when successfully calling TrySetCustomState()
    //
    //Usage:
    //   - Register your custom state with a unique ID for your plugin and a callback
    //   - Set your custom state as desired to push it to paired players. PlayerSync caches the value on clients that have registered the same state ID for your plugin.
    //   - When your callback runs, use TryGetCustomStateByObjectTableIndex to read the cached value for the sender in the same frame
    //   - Unregister your custom state when you are done with it and before your plugin unloads =D
    //

    /// <summary>
    /// A custom state is synced and sent to online, visible pairs in the same sense of how syncing modded pair data would work.
    /// For example, a state of a player that is "Looking to chat", or a DJ status of "IsNowPlaying", or a gamba game of "Looking to play" or "Table is open"
    /// </summary>
    /// <param name="stateId">Your state's custom id</param>
    /// <param name="callback">Called when a message arrives with your plugins message id. The payload data and player ObjectTable Index are params. This gets called on the Framework thread!</param>
    /// <param name="autoPushStateDataToVisiblePairs">Set this to true if PlayerSync should auto push the current state information to newly visible pairs via the registered callback, else false to disable this behavior.
    /// If this is disabled, only updates from TrySetCustomState will be propagated to visible/newly visible pairs.</param>
    /// <param name="invokeCallbackWhenExistingVisiblePairsBecomesVisibleAgain">Set this to true if PlayerSync should auto push the current state information of previously visible pairs via
    /// the registered callback, else false to disable this behavior. If this is disabled, only updates from TrySetCustomState will be propagated to visible/newly visible pairs.</param>
    /// <param name="statePairVisibility">Which pairs you push state to based on how the user is paired (Direct, Syncshell, ZoneSync, etc.)</param>
    /// <returns>True if the state was registered successfully. False if the registration is invalid or the state ID is already registered by your plugin.</returns>
    bool TryRegisterCustomState(string stateId, Action<string, int> callback, StatePairVisibility statePairVisibility, bool autoPushStateDataToVisiblePairs = true, bool invokeCallbackWhenExistingVisiblePairsBecomesVisibleAgain = true);

    /// <summary>
    /// Sends your custom state update to all visible pairs and sets the cached state if Auto Push is enabled for the given state
    /// Await the task to get the server's response, true if successful, else false if any errors occurred
    /// </summary>
    /// <param name="stateId">Your plugins custom state id</param>
    /// <param name="newValue">The value for your custom state, usually a JSON that is a base64 encoded and gzipped</param>
    /// <returns>Returns a GenericPluginApiResult type based on the result of the call</returns>
    Task<GenericPluginApiResult> TrySetCustomState(string stateId, string newValue);

    /// <summary>
    /// Get the latest value for your given state id for the given ObjectTable Index
    /// Call on the framework thread in the same frame in which you obtained the ObjectTable index.
    /// </summary>
    /// <param name="stateId">Your custom state's unique id that was previously registered</param>
    /// <param name="characterObjectId">The ObjectTable index passed to the state callback</param>
    /// <param name="latestValue">The latest value for your given state id for the given ObjectTable Index</param>
    /// <returns>True if successful, else false if an error occurred</returns>
    bool TryGetCustomStateByObjectTableIndex(string stateId, int characterObjectId, out string latestValue);

    /// <summary>
    /// Get the latest value for your given state id for the given UID
    /// </summary>
    /// <param name="stateId">Your custom state's unique id that was previously registered</param>
    /// <param name="uid"></param>
    /// <param name="latestValue">The latest value for your given state id for the given UID</param>
    /// <returns>True if successful, else false if an error occurred</returns>
    bool TryGetCustomStateByUid(string stateId, string uid, out string latestValue);

    /// <summary>
    /// Get the latest value for your given state id for the given Player Name
    /// Player Name should be in the format Some Name@World
    /// </summary>
    /// <param name="stateId">Your custom state's unique id that was previously registered</param>
    /// <param name="playerName">A player's name in the format of Some Name@World</param>
    /// <param name="latestValue">The latest value for your given state id for the given Player Name</param>
    /// <returns>True if successful, else false if an error occurred</returns>
    bool TryGetCustomStateByPlayerName(string stateId, string playerName, out string latestValue);

    /// <summary>
    /// Unregister a custom state from your plugin by unique state id
    /// </summary>
    /// <param name="stateId"></param>
    /// <returns>True if successfully unregistered, else false if an error occurred</returns>
    bool TryUnregisterCustomState(string stateId);

    //
    // Custom Messages
    //
    // Usage:
    //   - Register your custom message type with an ID unique to your plugin and pass a callback to receive it
    //   - Send an instance of the message with the given payload to specific recipient characters. Returns true if there were no errors, but they might not have received it if they were offline or don't have your plugin installed and enabled.
    //   - Unregister your custom message type when you are done with it and before your plugin unloads

    /// <summary>
    /// Registers a message ID for sending and receiving within your plugin.
    /// </summary>
    /// <param name="messageId">A unique identifier for this message</param>
    /// <param name="callback">Receives the message ID and payload on the message receive thread. Pass null for a send-only registration.</param>
    /// <returns>True if the id was registered successfully, else false</returns>
    bool TryRegisterCustomMessage(string messageId, Action<string, string>? callback = null);

    /// <summary>
    /// Call on the framework thread using character object indexes from the ObjectTable in the current frame. Await the task to get the server's response.
    /// This must be called on the Framework thread!
    /// </summary>
    /// <param name="messageId">Your registered unique message ID</param>
    /// <param name="payload">Serialized data, usually a JSON that is a base64 encoded and gzipped</param>
    /// <param name="recipientCharacterObjectIndexes">An array of Character ObjectTable IDs, ie the table entry index value for a given player.</param>
    /// <returns>Returns a GenericPluginApiResult type based on the result of the call</returns>
    Task<GenericPluginApiResult> TrySendCustomMessageToTargetObjectTableIndexes(string messageId, string payload, int[] recipientCharacterObjectIndexes);

    /// <summary>
    /// Sends a custom message to the target PlayerSync UIDs.
    /// This can be called from any thread.
    /// </summary>
    /// <param name="messageId">Your registered unique message ID</param>
    /// <param name="payload">Serialized data, usually a JSON that is a base64 encoded and gzipped</param>
    /// <param name="recipientUids">A list of valid PlayerSync UIDs with a maximum limit of 100</param>
    /// <returns>Returns a GenericPluginApiResult type based on the result of the call</returns>
    Task<GenericPluginApiResult> TrySendCustomMessageToTargetUids(string messageId, string payload, string[] recipientUids);

    /// <summary>
    /// Sends a custom message to the target PlayerSync pairs by name.
    /// Use the format PlayerName@World ie Some Player@Goblin
    /// This can be called from any thread.
    /// </summary>
    /// <param name="messageId">Your registered unique message ID</param>
    /// <param name="payload">Serialized data, usually a JSON that is a base64 encoded and gzipped</param>
    /// <param name="recipientPlayerNames">A list of valid player Name@World with a maximum limit of 100</param>
    /// <returns>Returns a GenericPluginApiResult type based on the result of the call</returns>
    Task<GenericPluginApiResult> TrySendCustomMessageToTargetPlayerNames(string messageId, string payload, string[] recipientPlayerNames);

    /// <summary>
    /// Unregisters a message ID and removes its callback.
    /// </summary>
    /// <param name="messageId">The message ID to unregister</param>
    /// <returns>True if the message ID was unregistered, else false</returns>
    bool TryUnregisterCustomMessage(string messageId);

    //
    // Direct Pair UIDs
    //

    /// <summary>
    /// Request the player to accept or deny your plugin's request for a key to retrieve their direct pairs UIDs.
    /// You should retain this key during the lifetime of your plugin.
    /// If you call this again after the user has already approved your plugin access, it'll return the key without prompting the user.
    /// A user may revoke this key and access at any time without notice
    /// </summary>
    /// <returns>The key to use for direct pair UIDs</returns>
    Task<string?> RequestOnlineDirectPairAccess();

    /// <summary>
    /// Retrieve a list of the player's online direct pairs
    /// </summary>
    /// <param name="key">The access key from successfully calling RequestOnlineDirectPairAccess()</param>
    /// <returns>An array of (string UID, string Ident) or null if not authorized. An empty list simply means no online direct pairs. Ident is a hashed ContentId</returns>
    (string UID, string Ident)[]? GetOnlineDirectPairs(string key);
}