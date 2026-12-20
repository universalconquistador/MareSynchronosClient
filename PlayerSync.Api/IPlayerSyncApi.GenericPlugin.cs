namespace PlayerSync.Api;

public partial interface IPlayerSyncApi
{
    /// <summary>The maximum payload size in UTF-8 bytes.</summary>
    int MaxPayloadSizeBytes();

    /// <summary>Minimum interval in milliseconds between sends per plugin, ID and data type (state or message).</summary>
    int SendRateLimitMs();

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
    /// <remarks>
    /// Set your plugin's shutdown flag before unregistering and check it in the callback.
    /// Unregistering does not stop a callback already in progress. Cancel any work it started before disposing its resources.
    /// </remarks>
    /// <param name="stateId">Your state's custom id</param>
    /// <param name="callback">Receives the state ID and object table index on the framework thread. Read the cached value in the same frame.</param>
    /// <param name="autoPushStateDataToVisiblePairs">Send this plugin's cached local state to newly visible pairs.</param>
    /// <param name="invokeCallbackWhenExistingVisiblePairsBecomesVisibleAgain">Invoke the callback with a returning pair's cached state when they become visible again.</param>
    /// <param name="statePairVisibility">Which pairs you push state to based on how the user is paired (Direct, Syncshell, ZoneSync, etc.)</param>
    /// <returns>True if the state was registered successfully. False if the registration is invalid or the state ID is already registered by your plugin.</returns>
    bool TryRegisterCustomState(string stateId, Action<string, int> callback, StatePairVisibility statePairVisibility, bool autoPushStateDataToVisiblePairs = true, bool invokeCallbackWhenExistingVisiblePairsBecomesVisibleAgain = true);

    /// <summary>
    /// Caches the new state before attempting to send it to eligible visible pairs.
    /// Await successive updates for the same state ID to preserve their order.
    /// </summary>
    /// <param name="stateId">Your plugin's custom state ID</param>
    /// <param name="newValue">The value for your custom state, usually a JSON that is a base64 encoded and gzipped</param>
    /// <returns>The numeric value of <see cref="GenericPluginApiResult"/>.</returns>
    Task<int> TrySetCustomState(string stateId, string newValue);

    /// <summary>
    /// Get the latest value for your given state id for the given ObjectTable Index
    /// Call on the framework thread in the same frame in which you obtained the ObjectTable index.
    /// </summary>
    /// <param name="stateId">Your custom state's unique id that was previously registered</param>
    /// <param name="characterObjectId">The ObjectTable index passed to the state callback</param>
    /// <returns>Whether a cached state was found and its latest value.</returns>
    (bool Success, string? Value) TryGetCustomStateByObjectTableIndex(string stateId, int characterObjectId);

    /// <summary>
    /// Get the latest value for your given state id for the given UID
    /// </summary>
    /// <param name="stateId">Your custom state's unique id that was previously registered</param>
    /// <param name="uid">The pair UID.</param>
    /// <returns>Whether a cached state was found and its latest value.</returns>
    (bool Success, string? Value) TryGetCustomStateByUid(string stateId, string uid);

    /// <summary>
    /// Get the latest value for your given state id for the given Player Name
    /// Player Name should be in the format Some Name@World
    /// </summary>
    /// <param name="stateId">Your custom state's unique id that was previously registered</param>
    /// <param name="playerName">A player's name in the format of Some Name@World</param>
    /// <returns>Whether a cached state was found and its latest value.</returns>
    (bool Success, string? Value) TryGetCustomStateByPlayerName(string stateId, string playerName);

    /// <summary>
    /// Unregister a custom state from your plugin by unique state id
    /// </summary>
    /// <param name="stateId">The registered state ID.</param>
    /// <returns>True if successfully unregistered, else false if an error occurred</returns>
    bool TryUnregisterCustomState(string stateId);

    //
    // Custom Messages
    //
    // Usage:
    //   - Register your custom message type with an ID unique to your plugin and pass a callback to receive it
    //   - Send an instance of the message with the given payload to specific recipient characters. A successful send does not guarantee delivery.
    //   - Unregister your custom message type when you are done with it and before your plugin unloads

    /// <summary>
    /// Registers a message ID for sending and receiving within your plugin.
    /// </summary>
    /// <remarks>
    /// Set your plugin's shutdown flag before unregistering and check it in the callback.
    /// Unregistering does not stop a callback already in progress. Cancel any work it started before disposing its resources.
    /// </remarks>
    /// <param name="messageId">A unique identifier for this message</param>
    /// <param name="callback">Receives the message ID and payload on a worker thread. Move game object access to the framework thread. Pass null for a send-only registration.</param>
    /// <returns>True if the id was registered successfully, else false</returns>
    bool TryRegisterCustomMessage(string messageId, Action<string, string>? callback = null);

    /// <summary>
    /// Call on the framework thread using character object indexes from the ObjectTable in the current frame. Await the task to get the server's response.
    /// This must be called on the Framework thread!
    /// </summary>
    /// <param name="messageId">Your registered unique message ID</param>
    /// <param name="payload">Serialized data, usually a JSON that is a base64 encoded and gzipped</param>
    /// <param name="recipientCharacterObjectIndexes">Up to 100 player object table indexes from the current frame.</param>
    /// <returns>The numeric value of <see cref="GenericPluginApiResult"/>.</returns>
    Task<int> TrySendCustomMessageToTargetObjectTableIndexes(string messageId, string payload, int[] recipientCharacterObjectIndexes);

    /// <summary>
    /// Sends a custom message to the target PlayerSync UIDs.
    /// This can be called from any thread.
    /// </summary>
    /// <param name="messageId">Your registered unique message ID</param>
    /// <param name="payload">Serialized data, usually a JSON that is a base64 encoded and gzipped</param>
    /// <param name="recipientUids">A list of valid PlayerSync UIDs with a maximum limit of 100</param>
    /// <returns>The numeric value of <see cref="GenericPluginApiResult"/>.</returns>
    Task<int> TrySendCustomMessageToTargetUids(string messageId, string payload, string[] recipientUids);

    /// <summary>
    /// Sends a custom message to the target PlayerSync pairs by name.
    /// Use the format PlayerName@World ie Some Player@Goblin
    /// This can be called from any thread.
    /// </summary>
    /// <param name="messageId">Your registered unique message ID</param>
    /// <param name="payload">Serialized data, usually a JSON that is a base64 encoded and gzipped</param>
    /// <param name="recipientPlayerNames">A list of valid player Name@World with a maximum limit of 100</param>
    /// <returns>The numeric value of <see cref="GenericPluginApiResult"/>.</returns>
    Task<int> TrySendCustomMessageToTargetPlayerNames(string messageId, string payload, string[] recipientPlayerNames);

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
    /// Requests access to online direct pairs. Await the result so the user can respond to the prompt.
    /// You should retain this key during the lifetime of your plugin.
    /// If you call this again after the user has already approved your plugin access, it'll return the key without prompting the user.
    /// A user may revoke this key and access at any time without notice
    /// </summary>
    /// <returns>The access key, or null if access was denied or the provider stopped.</returns>
    Task<string?> RequestOnlineDirectPairAccess();

    /// <summary>
    /// Gets the player's online direct pairs. ContentId is 0 if the character has not been identified locally.
    /// </summary>
    /// <param name="key">The access key from successfully calling RequestOnlineDirectPairAccess()</param>
    /// <returns>An array of UID and ContentId pairs, empty if disconnected or no direct pairs are online, or null if unauthorized.</returns>
    (string UID, ulong ContentId)[]? GetOnlineDirectPairs(string key);
}