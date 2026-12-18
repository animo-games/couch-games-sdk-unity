mergeInto(LibraryManager.library, {
    CGU_IsAvailable: function () {
        return typeof window !== 'undefined' && window.CouchGames ? 1 : 0;
    },

    CGU_Invoke: function (methodPtr, argsJsonPtr, objectPtr, callbackPtr, requestId) {
        var method = UTF8ToString(methodPtr);
        var argsJson = UTF8ToString(argsJsonPtr);
        var objectName = UTF8ToString(objectPtr);
        var callback = UTF8ToString(callbackPtr);

        // getLeaderboard: JsonUtility reads a null string as an empty one, so
        // each line member gains `hasName`, true when its `name` is a string
        // (a guest's is null). The platform's answer is left untouched.
        function markNamedMembers(key, value) {
            if (key !== 'members' || !Array.isArray(value))
                return value;
            return value.map(function (member) {
                if (!member || typeof member !== 'object')
                    return member;
                var marked = {};
                for (var field in member) {
                    if (Object.prototype.hasOwnProperty.call(member, field))
                        marked[field] = member[field];
                }
                marked.hasName = typeof member.name === 'string';
                return marked;
            });
        }

        function send(success, result, error) {
            var isPlatformResponse = result && typeof result === 'object' &&
                (Object.prototype.hasOwnProperty.call(result, 'success') ||
                 Object.prototype.hasOwnProperty.call(result, 'payload') ||
                 Object.prototype.hasOwnProperty.call(result, 'status'));
            var platformSuccess = success && (!isPlatformResponse || result.success !== false);
            var platformError = error || (isPlatformResponse && result.error ? String(result.error) : '');
            if (!platformError && isPlatformResponse && typeof result.message === 'string' &&
                (platformSuccess === false || result.conflict === true)) {
                // The platform reports failures in `message`; a refusal's
                // explanation must reach C# as `Error`.
                platformError = String(result.message);
            }
            var payload = isPlatformResponse ? result.payload : result;
            if (typeof payload === 'undefined')
                payload = null;
            if (isPlatformResponse && typeof result.status === 'string' && typeof payload === 'string') {
                // A loadSaveResult payload may be a JSON string rather than an
                // object.
                try {
                    var parsedPayload = JSON.parse(payload);
                    if (parsedPayload !== null && typeof parsedPayload === 'object')
                        payload = parsedPayload;
                } catch (parseError) {
                    // Swallow: fall through with the original string payload.
                }
            }
            var hasCurrentRevision = isPlatformResponse && typeof result.currentRevision === 'number' &&
                isFinite(result.currentRevision);
            var hasRevision = isPlatformResponse && typeof result.revision === 'number' &&
                isFinite(result.revision);
            // listExperiences and gameplayComplete answer `streak` beside the
            // payload; older platform builds omit it.
            var hasStreak = isPlatformResponse && typeof result.streak === 'number' &&
                isFinite(result.streak);
            // completeCampaign, unlockAchievement and flushSaves answer these
            // beside the payload.
            var flushed = isPlatformResponse && typeof result.flushed === 'number' &&
                isFinite(result.flushed) ? Math.trunc(result.flushed) : 0;
            SendMessage(objectName, callback, JSON.stringify({
                requestId: requestId,
                success: platformSuccess,
                error: platformError,
                payloadJson: JSON.stringify(payload),
                rawJson: JSON.stringify(typeof result === 'undefined' ? null : result,
                    method === 'getLeaderboard' ? markNamedMembers : undefined),
                persisted: isPlatformResponse && result.persisted === true,
                conflict: isPlatformResponse && result.conflict === true,
                hasCurrentRevision: hasCurrentRevision,
                currentRevision: hasCurrentRevision ? Math.trunc(result.currentRevision) : 0,
                status: isPlatformResponse && typeof result.status === 'string' ? result.status : '',
                message: isPlatformResponse && typeof result.message === 'string' ? result.message : '',
                metadataJson: JSON.stringify(isPlatformResponse && result.metadata !== undefined ? result.metadata : null),
                hasRevision: hasRevision,
                revision: hasRevision ? Math.trunc(result.revision) : 0,
                hostAuthoritative: isPlatformResponse && result.hostAuthoritative === true,
                hasStreak: hasStreak,
                streak: hasStreak ? Math.trunc(result.streak) : 0,
                alreadyCompleted: isPlatformResponse && result.alreadyCompleted === true,
                alreadyUnlocked: isPlatformResponse && result.alreadyUnlocked === true,
                flushed: flushed,
                // requestFullscreen and exitFullscreen: the state after the call.
                fullscreen: isPlatformResponse && result.fullscreen === true,
                // submitScore and getLeaderboard: JsonUtility reads a null
                // object as an empty one, so C# learns from these which were
                // there. Their fields travel in rawJson; scores are whole
                // numbers up to 2^53 - 1, which JSON carries exactly.
                hasEntry: isPlatformResponse && !!result.entry && typeof result.entry === 'object',
                hasBoard: isPlatformResponse && !!result.board && typeof result.board === 'object',
                hasPlayer: isPlatformResponse && !!result.player && typeof result.player === 'object'
            }));
        }

        try {
            // A dotted name reaches a namespace's call: "webrtc.connectSignaling",
            // "game.getSharedFileURL". The call runs with its namespace as `this`.
            var owner = window.CouchGames;
            var parts = method.split('.');
            for (var i = 0; owner && i < parts.length - 1; i++)
                owner = owner[parts[i]];
            var name = parts[parts.length - 1];
            if (!owner || typeof owner[name] !== 'function') {
                send(false, null, 'CouchGames.' + method + ' is unavailable');
                return;
            }
            var args = JSON.parse(argsJson || '[]');
            Promise.resolve(owner[name].apply(owner, args))
                .then(function (result) { send(true, result, ''); })
                .catch(function (error) {
                    send(false, null, error && error.message ? error.message : String(error));
                });
        } catch (error) {
            send(false, null, error && error.message ? error.message : String(error));
        }
    },

    // Whether window.CouchGames has this call; a dotted name reaches a
    // namespace's, as in CGU_Invoke. Older platform builds lack newer calls.
    CGU_HasCall: function (methodPtr) {
        var owner = typeof window !== 'undefined' ? window.CouchGames : null;
        var parts = UTF8ToString(methodPtr).split('.');
        for (var i = 0; owner && i < parts.length - 1; i++)
            owner = owner[parts[i]];
        return owner && typeof owner[parts[parts.length - 1]] === 'function' ? 1 : 0;
    },

    CGU_InitializeLobby: function (
        objectPtr,
        eventCallbackPtr,
        playersCallbackPtr,
        identityCallbackPtr,
        currentGameCallbackPtr) {
        var objectName = UTF8ToString(objectPtr);
        var eventCallback = UTF8ToString(eventCallbackPtr);
        var playersCallback = UTF8ToString(playersCallbackPtr);
        var identityCallback = UTF8ToString(identityCallbackPtr);
        var currentGameCallback = UTF8ToString(currentGameCallbackPtr);
        var sdk = typeof window !== 'undefined' ? window.CouchGames : null;
        var lobby = sdk && sdk.lobby;

        if (!lobby ||
            typeof lobby.onAnyEvent !== 'function' ||
            typeof lobby.onPlayersChanged !== 'function') {
            return 0;
        }

        lobby.onAnyEvent(function (eventName, data, senderUserId) {
            SendMessage(objectName, eventCallback, JSON.stringify({
                eventName: String(eventName || ''),
                dataJson: JSON.stringify(typeof data === 'undefined' ? null : data),
                senderUserId: senderUserId == null ? '' : String(senderUserId)
            }));
        });

        lobby.onPlayersChanged(function (players) {
            SendMessage(objectName, playersCallback, JSON.stringify({
                players: Array.isArray(players) ? players : []
            }));
        });

        try {
            var me = typeof lobby.getMe === 'function' ? lobby.getMe() : null;
            SendMessage(objectName, identityCallback, JSON.stringify(me == null ? null : me));
            var game = typeof lobby.getCurrentGame === 'function' ? lobby.getCurrentGame() : null;
            SendMessage(objectName, currentGameCallback, JSON.stringify(game == null ? null : game));
            if (typeof lobby.getLobbyPlayers === 'function') {
                SendMessage(objectName, playersCallback, JSON.stringify({
                    players: lobby.getLobbyPlayers() || []
                }));
            }
        } catch (error) {
            console.warn('[CouchGames Unity] Failed to read initial lobby state', error);
        }
        return 1;
    },

    // Play modes: onPlayModeSelected fires on registration when a mode is
    // already chosen, and again on every change.
    CGU_InitializePlayMode: function (objectPtr, callbackPtr) {
        var objectName = UTF8ToString(objectPtr);
        var callback = UTF8ToString(callbackPtr);
        var sdk = typeof window !== 'undefined' ? window.CouchGames : null;
        if (!sdk || typeof sdk.onPlayModeSelected !== 'function')
            return 0;
        sdk.onPlayModeSelected(function (mode, code) {
            SendMessage(objectName, callback, JSON.stringify({
                mode: mode == null ? '' : String(mode),
                code: code == null ? '' : String(code)
            }));
        });
        return 1;
    },

    CGU_GetPlayState: function () {
        var sdk = window.CouchGames;
        var state = {
            mode: sdk && typeof sdk.getPlayMode === 'function' ? (sdk.getPlayMode() || '') : '',
            code: sdk && typeof sdk.getShareCode === 'function' ? (sdk.getShareCode() || '') : '',
            joining: !!(sdk && typeof sdk.isJoining === 'function' && sdk.isJoining())
        };
        var json = JSON.stringify(state);
        var size = lengthBytesUTF8(json) + 1;
        var buffer = _malloc(size);
        stringToUTF8(json, buffer, size);
        return buffer;
    },

    // Fullscreen: onFullscreenChange reports every change, whoever made it, and
    // doesn't fire on registration. Optional: older platform builds lack it.
    CGU_InitializeFullscreen: function (objectPtr, callbackPtr) {
        var objectName = UTF8ToString(objectPtr);
        var callback = UTF8ToString(callbackPtr);
        var sdk = typeof window !== 'undefined' ? window.CouchGames : null;
        if (!sdk || typeof sdk.onFullscreenChange !== 'function')
            return 0;
        sdk.onFullscreenChange(function (fullscreen) {
            SendMessage(objectName, callback, JSON.stringify({ available: true, fullscreen: fullscreen === true }));
        });
        return 1;
    },

    CGU_InitializeSettings: function (objectPtr, callbackPtr) {
        var objectName = UTF8ToString(objectPtr);
        var callback = UTF8ToString(callbackPtr);
        var game = typeof window !== 'undefined' && window.CouchGames ? window.CouchGames.game : null;
        if (!game || typeof game.addSettingsChangeListener !== 'function')
            return 0;
        game.addSettingsChangeListener(function (settings) {
            SendMessage(objectName, callback, JSON.stringify({ muteAudio: !!settings && settings.muteAudio === true }));
        });
        return 1;
    },

    CGU_GetFullscreenState: function () {
        var sdk = window.CouchGames;
        var available = !!sdk && typeof sdk.requestFullscreen === 'function';
        var state = {
            available: available,
            fullscreen: available && typeof sdk.isFullscreen === 'function' && sdk.isFullscreen() === true,
            canToggle: available && typeof sdk.canToggleFullscreen === 'function' && sdk.canToggleFullscreen() === true
        };
        var json = JSON.stringify(state);
        var size = lengthBytesUTF8(json) + 1;
        var buffer = _malloc(size);
        stringToUTF8(json, buffer, size);
        return buffer;
    },

    CGU_GetMuteAudio: function () {
        var game = window.CouchGames && window.CouchGames.game;
        var settings = game ? game.settings : null;
        return settings && settings.muteAudio === true ? 1 : 0;
    },

    // Signaling events, all through one callback as { type, peerId, roomId,
    // dataJson, peerIds, iceServersJson }.
    CGU_InitializeWebRtc: function (objectPtr, callbackPtr) {
        var objectName = UTF8ToString(objectPtr);
        var callback = UTF8ToString(callbackPtr);
        var webrtc = window.CouchGames && window.CouchGames.webrtc;
        if (!webrtc || typeof webrtc.onSignal !== 'function')
            return 0;
        function post(message) {
            SendMessage(objectName, callback, JSON.stringify({
                type: message.type,
                peerId: message.peerId == null ? '' : String(message.peerId),
                roomId: message.roomId == null ? '' : String(message.roomId),
                dataJson: JSON.stringify(typeof message.data === 'undefined' ? null : message.data),
                peerIds: Array.isArray(message.peerIds) ? message.peerIds.map(String) : [],
                iceServersJson: JSON.stringify(Array.isArray(message.iceServers) ? message.iceServers : [])
            }));
        }
        webrtc.onSignal(function (peerId, data) { post({ type: 'signal', peerId: peerId, data: data }); });
        webrtc.onPeerJoined(function (peerId) { post({ type: 'peer-joined', peerId: peerId }); });
        webrtc.onPeerLeft(function (peerId) { post({ type: 'peer-left', peerId: peerId }); });
        webrtc.onPeerExists(function (peerId) { post({ type: 'peer-exists', peerId: peerId }); });
        if (typeof webrtc.onSignalingClosed === 'function')
            webrtc.onSignalingClosed(function (roomId) { post({ type: 'closed', roomId: roomId }); });
        if (typeof webrtc.onPeers === 'function')
            webrtc.onPeers(function (peerIds) { post({ type: 'peers', peerIds: peerIds }); });
        if (typeof webrtc.onIceServers === 'function')
            webrtc.onIceServers(function (iceServers) { post({ type: 'ice-servers', iceServers: iceServers }); });
        return 1;
    },

    CGU_LobbySendEvent: function (eventPtr, dataJsonPtr, targetJsonPtr) {
        var eventName = UTF8ToString(eventPtr);
        var dataJson = UTF8ToString(dataJsonPtr);
        var targetJson = UTF8ToString(targetJsonPtr);
        var lobby = window.CouchGames && window.CouchGames.lobby;
        if (!lobby || typeof lobby.sendEvent !== 'function') {
            console.warn('[CouchGames Unity] lobby.sendEvent is unavailable');
            return;
        }
        var target = JSON.parse(targetJson || '{}');
        if (!target || Object.keys(target).length === 0)
            target = null;
        lobby.sendEvent(eventName, JSON.parse(dataJson || 'null'), target);
    },

    CGU_LoadLatestSaveSync: function () {
        if (!window.CouchGames || typeof window.CouchGames.loadLatestSave !== 'function')
            return 0;
        var result = window.CouchGames.loadLatestSave();
        if (result == null)
            return 0;
        if (typeof result !== 'string')
            result = JSON.stringify(result);
        var size = lengthBytesUTF8(result) + 1;
        var buffer = _malloc(size);
        stringToUTF8(result, buffer, size);
        return buffer;
    },

    CGU_GetExperienceDateSync: function () {
        if (!window.CouchGames || typeof window.CouchGames.getExperienceDate !== 'function')
            return 0;
        var result = window.CouchGames.getExperienceDate();
        if (result == null)
            return 0;
        result = String(result);
        var size = lengthBytesUTF8(result) + 1;
        var buffer = _malloc(size);
        stringToUTF8(result, buffer, size);
        return buffer;
    },

    CGU_ExperienceListFiles: function () {
        var api = window.CouchGames && window.CouchGames.experience;
        var files = [];
        // Older platform builds have no experience namespace; report no files
        // rather than throwing.
        if (api && typeof api.listFiles === 'function') {
            try {
                var names = api.listFiles();
                if (names) {
                    for (var i = 0; i < names.length; i++)
                        files.push(String(names[i]));
                }
            } catch (error) {
                console.warn('[CouchGames Unity] experience.listFiles failed', error);
            }
        }
        var json = JSON.stringify({ files: files });
        var size = lengthBytesUTF8(json) + 1;
        var buffer = _malloc(size);
        stringToUTF8(json, buffer, size);
        return buffer;
    },

    CGU_ExperienceGetFile: function (fileNamePtr, objectPtr, callbackPtr, requestId) {
        var fileName = UTF8ToString(fileNamePtr);
        var objectName = UTF8ToString(objectPtr);
        var callback = UTF8ToString(callbackPtr);

        function fail(error) {
            SendMessage(objectName, callback, JSON.stringify({
                requestId: requestId, success: false, error: String(error), pointer: 0, length: 0
            }));
        }

        // The platform resolves with a bare ArrayBuffer built by the PARENT
        // page's realm, so `instanceof ArrayBuffer` is false here. Typed-array
        // constructors accept buffers from any realm; the byteLength check
        // keeps a non-buffer from becoming a successful zero-byte read.
        function toBytes(value) {
            if (!value || typeof value.byteLength !== 'number')
                return null;
            if (value.buffer && typeof value.byteOffset === 'number')
                return new Uint8Array(value.buffer, value.byteOffset, value.byteLength);
            return new Uint8Array(value);
        }

        try {
            var api = window.CouchGames && window.CouchGames.experience;
            if (!api || typeof api.getFile !== 'function') {
                fail('CouchGames.experience.getFile is unavailable');
                return;
            }
            Promise.resolve(api.getFile(fileName))
                .then(function (value) {
                    var bytes = toBytes(value);
                    if (!bytes) {
                        fail("Expected an ArrayBuffer for '" + fileName + "'");
                        return;
                    }
                    // Handed to C# on the wasm heap; C# copies it out and frees it.
                    var pointer = bytes.length > 0 ? _malloc(bytes.length) : 0;
                    if (bytes.length > 0)
                        HEAPU8.set(bytes, pointer);
                    SendMessage(objectName, callback, JSON.stringify({
                        requestId: requestId, success: true, error: '', pointer: pointer, length: bytes.length
                    }));
                })
                .catch(function (error) {
                    fail(error && error.message ? error.message : String(error));
                });
        } catch (error) {
            fail(error && error.message ? error.message : String(error));
        }
    },

    // The WebRTC star (CouchGamesStar.jspre, window.CouchGamesUnityStar): the
    // web SDK's star transport, driven from C# by CouchGamesStar.cs. Strings
    // returned here are freed by C# with CGU_Free.
    CGU_StarUnavailable: function () {
        var star = window.CouchGamesUnityStar;
        var reason = star ? star.unavailable() : 'no-webrtc-implementation';
        var size = lengthBytesUTF8(reason) + 1;
        var buffer = _malloc(size);
        stringToUTF8(reason, buffer, size);
        return buffer;
    },

    CGU_StarCreate: function (rosterPtr, nowMs) {
        var star = window.CouchGamesUnityStar;
        return star ? star.create(UTF8ToString(rosterPtr), nowMs) : 0;
    },

    CGU_StarRoster: function (handle, rosterPtr) {
        var star = window.CouchGamesUnityStar;
        if (star) star.roster(handle, UTF8ToString(rosterPtr));
    },

    CGU_StarStart: function (handle) {
        var star = window.CouchGamesUnityStar;
        if (star) star.start(handle);
    },

    CGU_StarSend: function (handle, peerPtr, framePtr) {
        var star = window.CouchGamesUnityStar;
        return star && star.send(handle, UTF8ToString(peerPtr), UTF8ToString(framePtr)) ? 1 : 0;
    },

    CGU_StarConnected: function (handle) {
        var star = window.CouchGamesUnityStar;
        var json = star ? star.connected(handle) : '[]';
        var size = lengthBytesUTF8(json) + 1;
        var buffer = _malloc(size);
        stringToUTF8(json, buffer, size);
        return buffer;
    },

    CGU_StarPoll: function (handle, nowMs) {
        var star = window.CouchGamesUnityStar;
        if (star) star.poll(handle, nowMs);
    },

    CGU_StarClose: function (handle) {
        var star = window.CouchGamesUnityStar;
        if (star) star.close(handle);
    },

    CGU_StarProbe: function (id, timeoutMs) {
        var star = window.CouchGamesUnityStar;
        if (star) star.probe(id, timeoutMs);
    },

    CGU_StarDrain: function () {
        var star = window.CouchGamesUnityStar;
        var json = star ? star.drain() : '';
        if (!json) return 0;
        var size = lengthBytesUTF8(json) + 1;
        var buffer = _malloc(size);
        stringToUTF8(json, buffer, size);
        return buffer;
    },

    CGU_Free: function (pointer) {
        if (pointer)
            _free(pointer);
    }
});
