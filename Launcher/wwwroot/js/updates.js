// auto-update checks for launcher + server repos
var pendingUpdates = {};
var _lastUpdateData = { updates: [] };
var _updateCheckSeq = 0;
var _dismissedUpdates = {};

function requestUpdateCheck() {
    _updateCheckSeq++;
    send('checkUpdates', { seq: _updateCheckSeq });
}

function onUpdateCheckResult(data) {
    if (data && data.seq !== undefined && data.seq !== _updateCheckSeq) return;
    _lastUpdateData = data || { updates: [] };
    _dismissedUpdates = {};
    renderUpdateBanners();
}

function isUpdateChannelVisible(channel) {
    if (channel === 'expcypress')
        return typeof launcherSettings !== 'undefined' && !!launcherSettings.updateExpCypress;
    return typeof launcherSettings === 'undefined' || !!launcherSettings.updateUpstream;
}

function renderUpdateBanners() {
    var container = document.getElementById('updateBannerContainer');
    if (!container) return;
    container.innerHTML = '';
    pendingUpdates = {};

    var updates = (_lastUpdateData && _lastUpdateData.updates) || [];
    updates.forEach(function (u) {
        if (!isUpdateChannelVisible(u.channel) || _dismissedUpdates[u.channel]) return;
        pendingUpdates[u.channel] = u;

        var isExternal = u.channel === 'expcypress';
        var actionButton = isExternal
            ? '<button class="btn btn-sm btn-primary update-btn" onclick="openUpdateRelease(\'' + u.channel + '\')">' + escapeHtml(t('updates.view_release')) + '</button>'
            : '<button class="btn btn-sm btn-primary update-btn" onclick="startUpdate(\'' + u.channel + '\')">' + escapeHtml(t('updates.update_btn')) + '</button>';

        var banner = document.createElement('div');
        banner.className = 'update-banner';
        banner.id = 'updateBanner_' + u.channel;
        banner.innerHTML =
            '<div class="update-banner-text">' +
                '<strong>' + escapeHtml(u.name) + '</strong> ' +
                '<span class="update-versions">' + escapeHtml(u.currentVersion) + ' &rarr; ' + escapeHtml(u.latestVersion) + '</span>' +
            '</div>' +
            '<div class="update-banner-actions">' +
                actionButton +
                '<button class="btn btn-sm btn-secondary update-dismiss-btn" onclick="dismissUpdate(\'' + u.channel + '\')">' + escapeHtml(t('updates.later')) + '</button>' +
            '</div>' +
            (isExternal ? '' :
                '<div class="update-progress" id="updateProgress_' + u.channel + '" style="display:none;">' +
                    '<div class="update-progress-bar" id="updateProgressBar_' + u.channel + '"></div>' +
                '</div>');
        container.appendChild(banner);
    });
}

function openUpdateRelease(channel) {
    var u = pendingUpdates[channel];
    var url = (u && u.releaseUrl) || 'https://github.com/NotLavaSoup/ExpCypress/releases';
    send('openExternal', { url: url });
}

function startUpdate(channel) {
    var u = pendingUpdates[channel];
    if (!u) return;

    var btn = document.querySelector('#updateBanner_' + channel + ' .update-btn');
    if (btn) { btn.disabled = true; btn.textContent = t('updates.downloading'); }

    var dismiss = document.querySelector('#updateBanner_' + channel + ' .update-dismiss-btn');
    if (dismiss) dismiss.style.display = 'none';

    var progress = document.getElementById('updateProgress_' + channel);
    if (progress) progress.style.display = '';

    send('startUpdate', { channel: channel, assetUrl: u.assetUrl, latestVersion: u.latestVersion });
}

function onUpdateProgress(data) {
    var bar = document.getElementById('updateProgressBar_' + data.channel);
    if (bar) bar.style.width = data.percent + '%';
}

function onUpdateComplete(data) {
    var banner = document.getElementById('updateBanner_' + data.channel);
    if (!banner) return;

    if (data.channel === 'launcher') {
        banner.innerHTML = '<div class="update-banner-text">' + t('updates.restarting') + '</div>';
    } else {
        banner.innerHTML = '<div class="update-banner-text"><strong>' + escapeHtml(pendingUpdates[data.channel]?.name || data.channel) + '</strong> ' + t('updates.updated_to', { version: escapeHtml(data.version) }) + '</div>';
        setTimeout(function () { banner.remove(); }, 5000);
    }
    delete pendingUpdates[data.channel];
}

function onUpdateError(data) {
    var banner = document.getElementById('updateBanner_' + data.channel);
    if (banner && pendingUpdates[data.channel]) {
        var retry = '<button class="btn btn-sm btn-primary" onclick="startUpdate(\'' + data.channel + '\')">' + t('updates.retry') + '</button>';
        banner.innerHTML =
            '<div class="update-banner-text update-error">' + t('updates.failed', { error: escapeHtml(data.error) }) + '</div>' +
            retry +
            '<button class="btn btn-sm btn-secondary" onclick="dismissUpdate(\'' + data.channel + '\')">' + t('updates.dismiss') + '</button>';
    }
}

function dismissUpdate(channel) {
    _dismissedUpdates[channel] = true;
    var banner = document.getElementById('updateBanner_' + channel);
    if (banner) banner.remove();
    delete pendingUpdates[channel];
}
