var LAUNCHER_SETTINGS_DEFAULTS = {
    color: 'yellow',
    showJoin: true,
    showBrowser: true,
    showHost: true,
    showPlaylists: true,
    showDocs: true,
    showInstances: true,
    showQuickGame: true,
    showQuickGameDir: true,
    showQuickMods: true,
    showSavedServers: true,
    showSideTunnel: true,
    showOfflineServers: false,
    showRecommendedModpackPrompts: true,
    modLoaderMaxCasFileSize: '1GB',
    modLoaderMaxThreads: -1,
    modLoaderLowerThreadPriority: true,
    joinConnectionDisplay: 'direct',
    updateUpstream: true,
    updateExpCypress: false
};

var launcherSettings = Object.assign({}, LAUNCHER_SETTINGS_DEFAULTS);
var _launcherDataDir = '';
var _settingsUpdatesInitialized = false;
var _settingsUpdateFlags = '';

function normalizeModMaxThreads(value, fallback) {
    var threads = parseInt(value, 10);
    if (!isFinite(threads)) return fallback;
    if (threads === 0) return 1;
    if (threads < -1) return -1;
    if (threads > 128) return 128;
    return threads;
}

function normalizeLauncherSettings(raw) {
    var settings = Object.assign({}, LAUNCHER_SETTINGS_DEFAULTS);
    if (raw && typeof raw === 'object') {
        Object.keys(LAUNCHER_SETTINGS_DEFAULTS).forEach(function(key) {
            var value = raw[key];
            if (value === undefined || value === null) return;
            if (typeof LAUNCHER_SETTINGS_DEFAULTS[key] === 'boolean') settings[key] = !!value;
            else if (typeof LAUNCHER_SETTINGS_DEFAULTS[key] === 'number') settings[key] = normalizeModMaxThreads(value, LAUNCHER_SETTINGS_DEFAULTS[key]);
            else settings[key] = String(value);
        });
    }
    if (['yellow', 'white', 'black'].indexOf(settings.color) === -1) settings.color = 'yellow';
    if (['direct', 'relay', 'both'].indexOf(settings.joinConnectionDisplay) === -1) settings.joinConnectionDisplay = 'direct';
    if (['1GB', '512MB', '256MB'].indexOf(settings.modLoaderMaxCasFileSize) === -1) settings.modLoaderMaxCasFileSize = '1GB';
    settings.modLoaderMaxThreads = normalizeModMaxThreads(settings.modLoaderMaxThreads, -1);
    return settings;
}

function applyLauncherSettings(raw, dataDir) {
    launcherSettings = normalizeLauncherSettings(raw);
    if (typeof _launcherColor === 'string' && ['yellow', 'white', 'black'].indexOf(_launcherColor) !== -1)
        launcherSettings.color = _launcherColor;
    if (dataDir) setLauncherDataDir(dataDir);
    applyLauncherSettingsToUi();
    maybeRequestUpdateCheck(false);
}

function applyLauncherSettingsToUi() {
    applySidebarVisibility();
    applyJoinVisibility();
    applyBrowserVisibility();
    syncSettingsControls();
}

function saveLauncherSettings() {
    if (typeof _launcherColor === 'string' && ['yellow', 'white', 'black'].indexOf(_launcherColor) !== -1)
        launcherSettings.color = _launcherColor;
    send('saveLauncherSettings', { settings: launcherSettings });
}

function maybeRequestUpdateCheck(force) {
    var flags = (launcherSettings.updateUpstream ? '1' : '0') + '|' + (launcherSettings.updateExpCypress ? '1' : '0');
    if (!force && _settingsUpdatesInitialized && flags === _settingsUpdateFlags) return;
    _settingsUpdatesInitialized = true;
    _settingsUpdateFlags = flags;
    if (typeof requestUpdateCheck === 'function') requestUpdateCheck();
}

function setLauncherDataDir(path) {
    _launcherDataDir = path || '';
    var el = document.getElementById('launcherDataPath');
    if (!el) return;
    el.textContent = _launcherDataDir || '%AppData%\\Cypress';
    el.title = _launcherDataDir || '';
}

function applySidebarVisibility() {
    var navMap = {
        join: 'showJoin',
        browser: 'showBrowser',
        host: 'showHost',
        playlists: 'showPlaylists',
        docs: 'showDocs',
        instances: 'showInstances'
    };
    document.querySelectorAll('[data-nav-feature]').forEach(function(el) {
        var key = navMap[el.getAttribute('data-nav-feature')];
        el.classList.toggle('is-hidden', !launcherSettings[key]);
    });
    var quickMap = {
        game: 'showQuickGame',
        gameDir: 'showQuickGameDir',
        mods: 'showQuickMods'
    };
    var anyQuick = false;
    document.querySelectorAll('[data-quick-feature]').forEach(function(el) {
        var key = quickMap[el.getAttribute('data-quick-feature')];
        var visible = !!launcherSettings[key];
        el.classList.toggle('is-hidden', !visible);
        if (visible) anyQuick = true;
    });
    var footer = document.querySelector('.sidebar-footer');
    if (footer) footer.classList.toggle('is-hidden', !anyQuick);
    ensureActiveTabVisible();
}

function isTabVisible(tab) {
    if (tab === 'settings') return true;
    var nav = document.querySelector('.nav-btn[data-tab="' + tab + '"]');
    if (!nav) return false;
    if (nav.style.display === 'none') return false;
    return !nav.classList.contains('is-hidden');
}

function ensureActiveTabVisible() {
    var active = document.querySelector('.tab-content.active');
    if (!active || !active.id) return;
    var tab = active.id.replace(/^tab-/, '');
    if (tab === 'profile' || tab === 'settings' || tab === 'moderator') return;
    if (isTabVisible(tab)) return;

    var order = ['join', 'host', 'browser', 'playlists', 'docs', 'instances', 'settings'];
    for (var i = 0; i < order.length; i++) {
        if (isTabVisible(order[i])) {
            if (typeof switchTab === 'function') switchTab(order[i]);
            return;
        }
    }
}

function applyJoinVisibility() {
    var saved = document.getElementById('savedServersContainer');
    if (saved) saved.classList.toggle('is-hidden', !launcherSettings.showSavedServers);
    var tunnel = document.getElementById('sideTunnelGroup');
    if (tunnel) tunnel.classList.toggle('is-hidden', !launcherSettings.showSideTunnel);
    updateJoinConnectionPills();
}

function applyBrowserVisibility() {
    if (typeof filterBrowserList === 'function') filterBrowserList();
}

function updateJoinConnectionPills() {
    var modeInput = document.getElementById('joinRelayMode');
    var mode = modeInput ? modeInput.value : 'Direct';
    var display = launcherSettings.joinConnectionDisplay;
    var showDirect = display !== 'relay' || mode === 'Direct';
    var showRelay = display !== 'direct' || mode === 'Relay';
    document.querySelectorAll('[data-relay-mode-group="join"] .relay-pill').forEach(function(btn) {
        var value = btn.getAttribute('data-value');
        var visible = value === 'Relay' ? showRelay : showDirect;
        btn.classList.toggle('is-hidden', !visible);
    });
}

function enforceJoinConnectionMode() {
    var input = document.getElementById('joinRelayMode');
    if (!input) return;
    if (launcherSettings.joinConnectionDisplay === 'direct') input.value = 'Direct';
    else if (launcherSettings.joinConnectionDisplay === 'relay') input.value = 'Relay';
    if (typeof syncRelayUi === 'function') syncRelayUi('join');
}

function setJoinConnectionDisplay(value) {
    if (['direct', 'relay', 'both'].indexOf(value) === -1) return;
    launcherSettings.joinConnectionDisplay = value;
    syncSettingsControls();
    enforceJoinConnectionMode();
    saveLauncherSettings();
}

function syncSettingsControls() {
    document.querySelectorAll('#tab-settings [data-setting]').forEach(function(el) {
        var key = el.getAttribute('data-setting');
        if (key && key in launcherSettings) el.checked = !!launcherSettings[key];
    });
    document.querySelectorAll('#joinConnectionDisplayControl [data-value]').forEach(function(btn) {
        var active = btn.getAttribute('data-value') === launcherSettings.joinConnectionDisplay;
        btn.classList.toggle('active', active);
        btn.setAttribute('aria-pressed', active ? 'true' : 'false');
    });
    var casSelect = document.getElementById('settingsModCasSize');
    if (casSelect) casSelect.value = launcherSettings.modLoaderMaxCasFileSize;
    var threadsInput = document.getElementById('settingsModMaxThreads');
    if (threadsInput) threadsInput.value = launcherSettings.modLoaderMaxThreads;

    syncSettingsGameSelect();
    var gameDir = document.getElementById('gameDirDisplay');
    var settingsGameDir = document.getElementById('settingsGameDirDisplay');
    if (gameDir && settingsGameDir) {
        settingsGameDir.textContent = gameDir.textContent;
        settingsGameDir.title = gameDir.title;
    }
    syncSettingsModControls();
    if (typeof _launcherColor === 'string') syncLauncherColorUi(_launcherColor);
}

function refreshSettingsPage() {
    if (_launcherDataDir) setLauncherDataDir(_launcherDataDir);
    syncSettingsControls();
}

function syncSettingsGameSelect() {
    var el = document.getElementById('settingsGameSelect');
    if (el) el.value = typeof getGame === 'function' ? getGame() : 'GW2';
}

function syncSettingsModControls() {
    var sidebarCb = document.getElementById('useModsCheckbox');
    var settingsCb = document.getElementById('settingsUseMods');
    if (sidebarCb && settingsCb) settingsCb.checked = sidebarCb.checked;

    var sidebarSel = document.getElementById('modPackSelect');
    var settingsSel = document.getElementById('settingsModPackSelect');
    if (!sidebarSel || !settingsSel) return;
    settingsSel.disabled = !(sidebarCb && sidebarCb.checked);
    if (settingsSel.options.length !== sidebarSel.options.length) {
        settingsSel.innerHTML = '';
        Array.from(sidebarSel.options).forEach(function(opt) {
            settingsSel.appendChild(opt.cloneNode(true));
        });
    }
    settingsSel.value = sidebarSel.value;
}

function syncSettingsModPackOptions() {
    syncSettingsModControls();
}

function onSettingsUseModsChanged(checked) {
    var cb = document.getElementById('useModsCheckbox');
    if (!cb) return;
    if (cb.checked !== checked) {
        cb.checked = checked;
        cb.dispatchEvent(new Event('change', { bubbles: true }));
    }
    syncSettingsModControls();
}

function onSettingsModPackChanged(value) {
    var sel = document.getElementById('modPackSelect');
    if (sel && sel.value !== value) sel.value = value;
}

function onSettingsModCasSizeChanged(value) {
    if (['1GB', '512MB', '256MB'].indexOf(value) === -1) value = '1GB';
    launcherSettings.modLoaderMaxCasFileSize = value;
    saveLauncherSettings();
}

function onSettingsModMaxThreadsChanged(value) {
    var threads = normalizeModMaxThreads(value, -1);
    launcherSettings.modLoaderMaxThreads = threads;
    var input = document.getElementById('settingsModMaxThreads');
    if (input) input.value = threads;
    saveLauncherSettings();
}

function syncLauncherColorUi(color) {
    document.querySelectorAll('#launcherColorOptions .color-option').forEach(function(btn) {
        var active = btn.getAttribute('data-color') === color;
        btn.classList.toggle('active', active);
        btn.setAttribute('aria-pressed', active ? 'true' : 'false');
    });
}

function selectLauncherColor(color) {
    if (['yellow', 'white', 'black'].indexOf(color) === -1) return;
    if (typeof applyLauncherColor === 'function') applyLauncherColor(color);
    launcherSettings.color = color;
    syncLauncherColorUi(color);
    saveLauncherSettings();
}

function openLauncherDataDir() {
    send('openLauncherDataDir', {});
}

function confirmResetLauncherData() {
    if (typeof cypressConfirm !== 'function') return;
    cypressConfirm(t('settings_page.reset_confirm_title'), t('settings_page.reset_confirm_body')).then(function(confirmed) {
        if (!confirmed) return;
        var btn = document.getElementById('settingsResetBtn');
        if (btn) btn.disabled = true;
        showStatus(t('settings_page.resetting'), 'info');
        send('resetLauncherData', {});
    });
}

function onLauncherDataReset(data) {
    if (data && data.ok) return;
    var btn = document.getElementById('settingsResetBtn');
    if (btn) btn.disabled = false;
    if (data && data.error) showStatus(data.error, 'error');
}

(function initSettingsPage() {
    document.querySelectorAll('#tab-settings [data-setting]').forEach(function(el) {
        el.addEventListener('change', function() {
            var key = el.getAttribute('data-setting');
            if (!key || !(key in launcherSettings)) return;
            launcherSettings[key] = !!el.checked;
            saveLauncherSettings();
            if (key === 'updateUpstream' || key === 'updateExpCypress') {
                maybeRequestUpdateCheck(true);
            } else {
                applySidebarVisibility();
                applyJoinVisibility();
                applyBrowserVisibility();
            }
        });
    });

    var sidebarCb = document.getElementById('useModsCheckbox');
    if (sidebarCb) sidebarCb.addEventListener('change', syncSettingsModControls);

    var sidebarSel = document.getElementById('modPackSelect');
    if (sidebarSel) {
        sidebarSel.addEventListener('change', function() {
            var settingsSel = document.getElementById('settingsModPackSelect');
            if (settingsSel) settingsSel.value = sidebarSel.value;
        });
    }

    syncSettingsModControls();
    syncLauncherColorUi(typeof _launcherColor === 'string' ? _launcherColor : 'yellow');
})();
