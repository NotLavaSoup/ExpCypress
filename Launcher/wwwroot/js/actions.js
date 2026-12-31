function setGameDir(path) {
    const d = document.getElementById('gameDirDisplay');
    d.textContent = path || t('sidebar.no_dir');
    d.title = path || '';
    const s = document.getElementById('settingsGameDirDisplay');
    if (s) {
        s.textContent = d.textContent;
        s.title = d.title;
    }
}
function selectGameDirectory() { send('selectGameDir', {}); }
function autoFindDirectory() { send('autoFindDir', {}); }

document.getElementById('useModsCheckbox').addEventListener('change', function () {
    document.getElementById('modPackSelect').disabled = !this.checked;
    if (this.checked) send('getModPacks', {});
    updateModStatusPill();
});

function updateModStatusPill() {
    var pill = document.getElementById('modStatusPill');
    var label = document.getElementById('modStatusLabel');
    if (!pill || !label) return;
    var modsOn = document.getElementById('useModsCheckbox').checked;
    pill.classList.toggle('mods-on', modsOn);
    label.textContent = modsOn ? t('sidebar.mods_enabled') : t('sidebar.vanilla');
}

function setModpackMode(mode) {
    mode = mode === 'required' ? 'required' : 'recommended';
    var input = document.getElementById('modpackMode');
    if (input) input.value = mode;
    var control = document.getElementById('modpackModeControl');
    if (control) {
        control.querySelectorAll('.segmented-btn').forEach(function (btn) {
            btn.classList.toggle('active', btn.getAttribute('data-value') === mode);
        });
    }
    var hint = document.getElementById('modpackModeHint');
    if (hint) {
        var key = mode === 'required' ? 'host.modpack_mode_required_hint' : 'host.modpack_mode_recommended_hint';
        hint.setAttribute('data-i18n', key);
        var text = t(key);
        hint.textContent = text === key ? '' : text;
    }
}

function togglePlaylist() {
    const checked = document.getElementById('usePlaylist').checked;
    document.getElementById('playlistSelect').disabled = !checked;
    const trigger = document.getElementById('playlistSelectTrigger');
    if (trigger) trigger.disabled = !checked;
    if (checked) send('getPlaylists', {});
}

var _launchPending = false;

function getServerEntityLimit(serverIPVal) {
    function pick(obj) {
        if (!obj || obj.entityLimit === undefined || obj.entityLimit === null) return 0;
        var value = Math.floor(+obj.entityLimit);
        return isFinite(value) && value > 0 ? value : 0;
    }
    var candidates = [];
    if (serverIPVal) {
        candidates.push(String(serverIPVal));
        candidates.push(String(serverIPVal) + ':14638');
    }
    if (typeof selectedBrowserKey !== 'undefined' && selectedBrowserKey) candidates.push(String(selectedBrowserKey));
    if (typeof serverStatusCache !== 'undefined' && serverStatusCache) {
        for (var i = 0; i < candidates.length; i++) {
            var fromCandidate = pick(serverStatusCache[candidates[i]]);
            if (fromCandidate) return fromCandidate;
        }
        for (var k in serverStatusCache) {
            var st = serverStatusCache[k];
            if (!st) continue;
            if (candidates.indexOf(k) >= 0 || (st.address && candidates.indexOf(String(st.address)) >= 0)) {
                var fromEntry = pick(st);
                if (fromEntry) return fromEntry;
            }
        }
    }
    if (typeof selectedBrowserKey !== 'undefined' && selectedBrowserKey && typeof findBrowserServer === 'function') {
        var fromBrowser = pick(findBrowserServer(selectedBrowserKey));
        if (fromBrowser) return fromBrowser;
    }
    return 0;
}

function joinServer() {
    if (_launchPending) return;
    _launchPending = true;
    setTimeout(function() { _launchPending = false; }, 3000);
    // if the selected browser server has a password and none was entered, prompt
    if (typeof selectedBrowserKey !== 'undefined' && selectedBrowserKey) {
        var srv = typeof findBrowserServer === 'function' ? findBrowserServer(selectedBrowserKey) : null;
        if (srv && srv.hasPassword && !document.getElementById('serverPassword').value) {
            showPasswordModal(selectedBrowserKey);
            return;
        }
    }
    parseRelayLink('join');
    const joinMode = document.getElementById('joinRelayMode').value;
    const serverIPVal = joinMode === 'Relay' ? '' : document.getElementById('serverIP').value;
    var cachedStatus = typeof serverStatusCache !== 'undefined' ? serverStatusCache[serverIPVal] : null;
    var gamePort = cachedStatus && cachedStatus.gamePort ? cachedStatus.gamePort : 0;
    if (!gamePort && typeof window._selectedBrowserGamePort !== 'undefined' && window._selectedBrowserGamePort)
        gamePort = window._selectedBrowserGamePort;
    // Side Tunnel port: explicit input wins; otherwise try the selected browser
    // entry / cached server info (their port is the side-channel port).
    var sideTunnelField = document.getElementById('sidetunnelPort');
    var sideTunnelPort = sideTunnelField ? sideTunnelField.value.trim() : '';
    var joinEntityLimit = getServerEntityLimit(serverIPVal);
    if (!sideTunnelPort) {
        if (joinMode === 'Relay') {
            sideTunnelPort = '14638';
        } else {
            if (typeof selectedBrowserKey !== 'undefined' && selectedBrowserKey) {
                var _keyParts = String(selectedBrowserKey).split(':');
                var _keyPort = parseInt(_keyParts[_keyParts.length - 1], 10);
                if (_keyPort > 0 && _keyPort <= 65535) sideTunnelPort = String(_keyPort);
            }
            if (!sideTunnelPort && cachedStatus && isFinite(+cachedStatus.port)) {
                var _cachedPort = Math.floor(+cachedStatus.port);
                if (_cachedPort > 0 && _cachedPort <= 65535) sideTunnelPort = String(_cachedPort);
            }
        }
    }

    send('join', {
        username: document.getElementById('username').value,
        serverIP: serverIPVal,
        gamePort: gamePort,
        joinConnectionMode: joinMode,
        joinRelayPreset: document.getElementById('joinRelayPreset').value,
        joinRelayAddress: document.getElementById('joinRelayAddress').value,
        joinRelayKey: document.getElementById('joinRelayKey').value,
        sidetunnelPort: sideTunnelPort,
        serverPassword: document.getElementById('serverPassword').value,
        fov: document.getElementById('fov').value,
        additionalArgs: document.getElementById('additionalArgs').value,
        entityCapacity: joinEntityLimit || 64,
        useMods: document.getElementById('useModsCheckbox').checked,
        modPack: document.getElementById('modPackSelect').value,
        game: getGame()
    });
}

function getLoadscreenOverrides() {
    if (getGame() !== 'GW2') return {};
    const levelId = document.getElementById('levelPicker').value;
    const modeId = document.getElementById('modePicker').value;
    const key = levelId + '+' + modeId;
    return GW2_LOADSCREEN_OVERRIDES[key] || {};
}

function toggleVpnFields() {
    var el = document.getElementById('vpnFieldsContainer');
    if (el) el.style.display = document.getElementById('hostVpnEnabled').checked ? '' : 'none';
}

function onEmancipationToggled() {
    const on = document.getElementById('emancipated').checked;
    const group = document.getElementById('centralizedFeaturesGroup');
    if (!group) return;
    // display:contents has no box for opacity/pointer-events to take effect on.
    // Disable the real checkbox controls and style their rows/sliders directly.
    group.classList.toggle('decentralized-disabled', on);
    group.querySelectorAll('input.toggle-input').forEach(function (input) {
        input.disabled = on;
    });
}

function startServer() {
    if (_launchPending) return;
    _launchPending = true;
    setTimeout(function() { _launchPending = false; }, 3000);
    var isRelay = document.getElementById('hostRelayMode').value === 'Relay';
    var hasKey = document.getElementById('hostRelayKey').value.trim();
    if (isRelay && !hasKey) {
        requestRelayLeaseAndStart();
        return;
    }
    doStartServer();
}

function doStartServer() {
    const argsField = document.getElementById('serverArgsPreview');
    const serverArgs = argsField ? argsField.value : '';
    const lsOverrides = getLoadscreenOverrides();
    if (!document.getElementById('hostRelayAddress').value && _hostRelayRegion !== 'off') {
        document.getElementById('hostRelayAddress').value = RELAY_SERVERS[_hostRelayRegion] || RELAY_SERVERS.na;
    }
    send('startServer', {
        deviceIP: document.getElementById('deviceIP').value,
        hostConnectionMode: document.getElementById('hostRelayMode').value,
        hostRelayPreset: document.getElementById('hostRelayPreset').value,
        hostRelayAddress: document.getElementById('hostRelayAddress').value,
        hostRelayKey: document.getElementById('hostRelayKey').value,
        hostRelayServerName: document.getElementById('hostRelayServerName').value,
        hostRelayJoinLink: document.getElementById('hostRelayJoinLink').value,
        hostRelayCode: document.getElementById('hostRelayCode').value,
        level: document.getElementById('level').value,
        inclusion: document.getElementById('inclusion').value,
        startPoint: document.getElementById('startPoint').value,
        dedicatedPassword: document.getElementById('dedicatedPassword').value,
        playerCount: document.getElementById('playerCount').value,
        entityCapacity: document.getElementById('entityCapacity') ? document.getElementById('entityCapacity').value : '64',
        usePlaylist: document.getElementById('usePlaylist').checked,
        playlist: document.getElementById('playlistSelect').value,
        allowAIBackfill: document.getElementById('allowAIBackfill').checked,
        serverAdditionalArgs: serverArgs,
        useMods: document.getElementById('useModsCheckbox').checked,
        modPack: document.getElementById('modPackSelect').value,
        game: getGame(),
        serverName: getMotdRaw(),
        serverIcon: document.getElementById('serverIconData').value,
        listedInBrowser: document.getElementById('listedInBrowser').checked,
        emancipated: document.getElementById('emancipated').checked,
        blockIdNames: document.getElementById('blockIdNames').checked,
        requireCypressAccount: document.getElementById('requireCypressAccount').checked,
        allowGlobalMods: document.getElementById('allowGlobalMods').checked,
  autoRestartAfterCrash: document.getElementById('autoRestartAfterCrash').checked,
  modpackUrl: document.getElementById('modpackUrl').value,
  modpackMode: document.getElementById('modpackMode').value,
  vpnType: document.getElementById('hostVpnEnabled').checked ? document.getElementById('hostVpnType').value : '',
        vpnNetwork: document.getElementById('hostVpnEnabled').checked ? document.getElementById('hostVpnNetwork').value : '',
        vpnPassword: document.getElementById('hostVpnEnabled').checked ? document.getElementById('hostVpnPassword').value : '',
        loadScreenGameMode: lsOverrides.mode || '',
        loadScreenLevelName: lsOverrides.name || '',
        loadScreenLevelDescription: lsOverrides.desc || '',
        loadScreenUIAssetPath: lsOverrides.asset || ''
    });
}

function loadUserData(data) {
    if (data.game) {
        isApplyingBackendState = true;
        selectGame(data.game);
        isApplyingBackendState = false;
    }
    if (data.detectedDeviceIP !== undefined) {
        detectedDeviceIP = data.detectedDeviceIP || '';
    }
    if (data.username !== undefined) document.getElementById('username').value = data.username;
    if (data.fov !== undefined) {
        document.getElementById('fov').value = data.fov;
    }
    if (data.additionalArgs !== undefined) document.getElementById('additionalArgs').value = data.additionalArgs;
    if (data.launcherColor !== undefined && typeof applyLauncherColor === 'function') applyLauncherColor(data.launcherColor);
    else if (data.darkMode !== undefined && typeof applyDarkMode === 'function') applyDarkMode(!!data.darkMode);
    if (typeof syncProfileDisplay === 'function') syncProfileDisplay();
    if (data.serverIP !== undefined) document.getElementById('serverIP').value = data.serverIP;
    if (data.joinConnectionMode !== undefined) document.getElementById('joinRelayMode').value = normalizeConnectionMode(data.joinConnectionMode);
    if (data.joinRelayPreset !== undefined) document.getElementById('joinRelayPreset').value = data.joinRelayPreset;
    if (data.joinRelayAddress !== undefined) document.getElementById('joinRelayAddress').value = data.joinRelayAddress;
    if (data.joinRelayKey !== undefined) document.getElementById('joinRelayKey').value = data.joinRelayKey;
    if (data.serverPassword !== undefined) document.getElementById('serverPassword').value = data.serverPassword;
    if (data.gameDir !== undefined) setGameDir(data.gameDir || '');
    if (data.deviceIP !== undefined) document.getElementById('deviceIP').value = data.deviceIP;
    if (data.relayServers && typeof applyRelayServersConfig === 'function')
        applyRelayServersConfig(data.relayServers);
    if (data.hostConnectionMode !== undefined) {
        var restoredMode = normalizeConnectionMode(data.hostConnectionMode);
        document.getElementById('hostRelayMode').value = restoredMode;
    }
    if (data.hostRelayPreset !== undefined) document.getElementById('hostRelayPreset').value = data.hostRelayPreset;
    if (data.hostRelayAddress !== undefined) document.getElementById('hostRelayAddress').value = data.hostRelayAddress;
    if (data.hostRelayKey !== undefined) document.getElementById('hostRelayKey').value = data.hostRelayKey;
    if (data.hostRelayServerName !== undefined) document.getElementById('hostRelayServerName').value = data.hostRelayServerName;
    if (data.hostRelayJoinLink !== undefined) document.getElementById('hostRelayJoinLink').value = data.hostRelayJoinLink;
    if (data.hostRelayCode !== undefined) {
        document.getElementById('hostRelayCode').value = data.hostRelayCode;
    }
    if (data.hostRelayJoinLink) {
        var codeVal = document.getElementById('hostRelayCodeValue');
        if (codeVal) codeVal.value = data.hostRelayJoinLink;
        var codeDisp = document.getElementById('hostRelayCodeDisplay');
        if (codeDisp) codeDisp.style.display = '';
    }
    if (data.dedicatedPassword !== undefined) document.getElementById('dedicatedPassword').value = data.dedicatedPassword;
    if (data.listedInBrowser !== undefined) document.getElementById('listedInBrowser').checked = data.listedInBrowser;
    if (data.playerCount !== undefined) document.getElementById('playerCount').value = data.playerCount;
    if (data.entityCapacity !== undefined) {
        const entityCapacityEl = document.getElementById('entityCapacity');
        if (entityCapacityEl) entityCapacityEl.value = data.entityCapacity;
    }
    if (data.level) {
        let levelPickerVal = data.level;
        // GW1: saved level IDs don't include variant suffix, find matching option
        if (getGame() === 'GW1') {
            const el = document.getElementById('levelPicker');
            const match = el ? Array.from(el.options).find(o => o.value === data.level || o.value.startsWith(data.level + '#')) : null;
            if (match) levelPickerVal = match.value;
        }
        setSelectValue('levelPicker', levelPickerVal);
        document.getElementById('level').value = data.level;
    }
    if (data.inclusion) {
        document.getElementById('inclusion').value = data.inclusion;
        const inclusionParts = parseInclusionValue(data.inclusion);
        let modeVal = inclusionParts.GameMode || '';
        // GW1: strip variant suffix (trailing digit) from mode ID for the picker
        if (getGame() === 'GW1' && modeVal && /\d$/.test(modeVal)) {
            modeVal = modeVal.replace(/\d+$/, '');
        }
        setSelectValue('modePicker', modeVal);
        setSelectValue('todPicker', inclusionParts.TOD);
        setSelectValue('hostedModePicker', inclusionParts.HostedMode);
    }
    if (data.startPoint) {
        document.getElementById('startPoint').value = data.startPoint;
        setSelectValue('startPointPicker', data.startPoint);
    }
    if (data.serverName !== undefined) setMotdRaw(data.serverName);
    if (data.modpackUrl !== undefined) document.getElementById('modpackUrl').value = data.modpackUrl;
    if (data.modpackMode !== undefined) setModpackMode(data.modpackMode);
    else if (data.modpackRequired !== undefined) setModpackMode(data.modpackRequired ? 'required' : 'recommended');
    if (data.serverIcon && typeof isValidBase64 === 'function' && isValidBase64(data.serverIcon)) {
        document.getElementById('serverIconData').value = data.serverIcon;
        document.getElementById('serverIconPreview').innerHTML = '<img src="data:image/jpeg;base64,' + data.serverIcon + '" alt="Server Icon" draggable="false">';
        document.getElementById('clearIconBtn').style.display = '';
    }
    if (data.serverList && typeof setServerList === 'function') {
        setServerList(data.serverList);
        if (typeof pingAllServers === 'function') pingAllServers();
    }
    if (typeof applyLauncherSettings === 'function') applyLauncherSettings(data.settings, data.dataDir);
    else if (typeof refreshSettingsPage === 'function') refreshSettingsPage();

    syncPickerCompatibility();
    onInclusionChanged();
    syncSegmentedGroup('todPicker');
    syncSegmentedGroup('hostedModePicker');
    if (typeof enforceJoinConnectionMode === 'function') enforceJoinConnectionMode();
    syncRelayUi('join');
    syncRelayUi('host');
    updateDetectedDeviceIpNote();
    onEmancipationToggled();
}

function showStatus(text, level) {
    const el = document.getElementById('gameStatus');
    document.getElementById('gameStatusText').textContent = text;
    el.className = 'game-status ' + level;
    el.style.display = '';
    clearTimeout(el._t);
    el._t = setTimeout(() => el.style.display = 'none', 8000);
}

let plEntryCount = 0;
