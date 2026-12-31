// Required-modpack download and installation flow.

var _modpackState = null;

var _modpackStageKeys = {
    preparing_loader: 'modpack.stage_preparing_loader',
    downloading: 'modpack.stage_downloading',
    extracting: 'modpack.stage_extracting',
    installing: 'modpack.stage_installing',
    preparing: 'modpack.stage_preparing',
    indexing_game: 'modpack.stage_indexing_game',
    loading_mods: 'modpack.stage_loading_mods',
    applying_handlers: 'modpack.stage_applying_handlers',
    preparing_moddata: 'modpack.stage_preparing_moddata',
    creating_links: 'modpack.stage_creating_links',
    applying_mods: 'modpack.stage_applying_mods',
    writing_archives: 'modpack.stage_writing_archives',
    finalizing: 'modpack.stage_finalizing',
    complete: 'modpack.stage_complete'
};

function handleModpackMessage(data) {
    if (!data || !data.type) return;
    switch (data.type) {
        case 'modpackRequiredPrompt': onModpackPrompt(data); break;
        case 'modpackInstallAccepted': onModpackAccepted(data); break;
        case 'modpackProgress': onModpackProgress(data); break;
        case 'modpackRejected': onModpackRejected(data); break;
        case 'modpackError': onModpackError(data); break;
        case 'modpackCancelled': onModpackCancelled(data); break;
        case 'modpackInstalled': onModpackInstalled(data); break;
    }
}

function modpackStageLabel(stage) {
    if (!stage) return t('modpack.stage_installing');
    var key = _modpackStageKeys[stage];
    if (key) {
        var label = t(key);
        if (label !== key) return label;
    }
    return stage;
}

function setModpackStep(step) {
    var steps = {
        prompt: 'modpackStepPrompt',
        location: 'modpackStepLocation',
        progress: 'modpackStepProgress',
        error: 'modpackStepError'
    };
    Object.keys(steps).forEach(function (name) {
        var el = document.getElementById(steps[name]);
        if (el) el.style.display = name === step ? '' : 'none';
    });
    if (_modpackState) _modpackState.step = step;
}

function modpackCloseModal() {
    var backdrop = document.getElementById('modpackModalBackdrop');
    if (backdrop) backdrop.style.display = 'none';
    _modpackState = null;
}

function onModpackPrompt(data) {
    var required = data.required === true || data.mode === 'required';
    _modpackState = {
        requestId: data.requestId || '',
        url: data.url || '',
        suggestedName: data.suggestedName || '',
        existingPacks: Array.isArray(data.existingPacks) ? data.existingPacks.filter(function (p) { return typeof p === 'string' && p; }) : [],
        supported: data.supported !== false,
        required: required,
        serverAddress: data.serverAddress || '',
        step: 'prompt',
        installing: false,
        cancelling: false,
        lastPayload: null
    };

    var titleKey = required ? 'modpack.prompt_title' : 'modpack.prompt_title_recommended';
    var descKey = required ? 'modpack.prompt_desc' : 'modpack.prompt_desc_recommended';
    var cancelKey = required ? 'modpack.cancel' : 'modpack.not_now';
    var titleEl = document.getElementById('modpackTitle');
    if (titleEl) {
        titleEl.setAttribute('data-i18n', titleKey);
        titleEl.textContent = t(titleKey);
    }
    var descEl = document.getElementById('modpackPromptDesc');
    if (descEl) {
        descEl.setAttribute('data-i18n', descKey);
        var descText = t(descKey);
        descEl.textContent = descText === descKey && !required
            ? 'This server recommends a modpack. You can install it now for the intended experience, or skip and join without it.'
            : descText;
    }
    var cancelEl = document.getElementById('modpackPromptCancelBtn');
    if (cancelEl) {
        cancelEl.setAttribute('data-i18n', cancelKey);
        var cancelText = t(cancelKey);
        cancelEl.textContent = cancelText === cancelKey && !required ? 'Not now' : cancelText;
    }
    var dontAsk = document.getElementById('modpackDontAsk');
    if (dontAsk) dontAsk.checked = false;
    var suppressRow = document.getElementById('modpackSuppressRow');
    if (suppressRow) suppressRow.style.display = required ? 'none' : '';

    var urlEl = document.getElementById('modpackUrlText');
    if (urlEl) urlEl.textContent = _modpackState.url;

    var serverLine = document.getElementById('modpackServerLine');
    var serverAddr = document.getElementById('modpackServerAddress');
    if (_modpackState.serverAddress) {
        if (serverAddr) serverAddr.textContent = _modpackState.serverAddress;
        if (serverLine) serverLine.style.display = '';
    } else if (serverLine) {
        serverLine.style.display = 'none';
    }

    var downloadBtn = document.getElementById('modpackDownloadBtn');
    if (downloadBtn) downloadBtn.disabled = !_modpackState.supported;
    var unsupported = document.getElementById('modpackUnsupportedNote');
    if (unsupported) unsupported.style.display = _modpackState.supported ? 'none' : '';

    var backdrop = document.getElementById('modpackModalBackdrop');
    if (backdrop) backdrop.style.display = 'flex';
    setModpackStep('prompt');
}

function modpackShowLocation() {
    if (!_modpackState || !_modpackState.supported) return;
    var dontAskEl = document.getElementById('modpackDontAsk');
    if (!_modpackState.required && dontAskEl && dontAskEl.checked) {
        _modpackState.dontAsk = true;
        send('modpackSuppress', { requestId: _modpackState.requestId });
    }

    var nameInput = document.getElementById('modpackNewName');
    if (nameInput) nameInput.value = _modpackState.suggestedName || 'ServerPack';

    var existingSelect = document.getElementById('modpackExistingSelect');
    var overwriteRadio = document.getElementById('modpackModeOverwrite');
    var newRadio = document.getElementById('modpackModeNew');
    var hasExisting = _modpackState.existingPacks.length > 0;

    if (existingSelect) {
        existingSelect.innerHTML = '';
        _modpackState.existingPacks.forEach(function (pack) {
            var opt = document.createElement('option');
            opt.value = pack;
            opt.textContent = pack;
            existingSelect.appendChild(opt);
        });
        if (hasExisting) existingSelect.value = _modpackState.existingPacks[0];
        else {
            var empty = document.createElement('option');
            empty.value = '';
            empty.textContent = t('modpack.no_existing_packs');
            existingSelect.appendChild(empty);
        }
    }

    if (overwriteRadio) {
        overwriteRadio.disabled = !hasExisting;
        overwriteRadio.checked = false;
    }
    if (newRadio) newRadio.checked = true;
    if (nameInput) nameInput.disabled = false;

    _modpackState.installing = false;
    _modpackState.lastPayload = null;
    var installBtn = document.getElementById('modpackInstallBtn');
    if (installBtn) installBtn.disabled = false;
    clearModpackLocationError();
    setModpackStep('location');
    onModpackModeChange();
}

function onModpackModeChange() {
    var overwriteRadio = document.getElementById('modpackModeOverwrite');
    var overwrite = !!(overwriteRadio && overwriteRadio.checked);
    var hasExisting = !!(_modpackState && _modpackState.existingPacks.length > 0);

    var nameInput = document.getElementById('modpackNewName');
    var existingSelect = document.getElementById('modpackExistingSelect');
    var newCard = document.getElementById('modpackNewCard');
    var overwriteCard = document.getElementById('modpackOverwriteCard');

    if (nameInput) nameInput.disabled = overwrite;
    if (existingSelect) existingSelect.disabled = !overwrite || !hasExisting;
    if (newCard) {
        newCard.classList.toggle('selected', !overwrite);
        newCard.classList.toggle('disabled', overwrite);
    }
    if (overwriteCard) {
        overwriteCard.classList.toggle('selected', overwrite);
        overwriteCard.classList.toggle('disabled', !hasExisting);
    }
    clearModpackLocationError();
}

function showModpackLocationError(message) {
    var el = document.getElementById('modpackLocationError');
    if (!el) return;
    el.textContent = message || '';
    el.style.display = message ? '' : 'none';
}

function clearModpackLocationError() {
    showModpackLocationError('');
}

function validateModpackName(name) {
    if (!name) return t('modpack.err_name_required');
    if (name.length > 48) return t('modpack.err_name_length');
    if (/[\\/:*?"<>|]/.test(name) || /[\x00-\x1f]/.test(name) || name.endsWith('.') || name.endsWith(' ')) return t('modpack.err_name_invalid');
    var stem = name.split('.')[0].trim().toUpperCase();
    if (stem === 'CON' || stem === 'PRN' || stem === 'AUX' || stem === 'NUL' || /^(COM|LPT)[1-9]$/.test(stem)) return t('modpack.err_name_reserved');
    if (/^__cypress_/i.test(name)) return t('modpack.err_name_reserved');
    if (_modpackState && _modpackState.existingPacks.some(function (p) { return p.toLowerCase() === name.toLowerCase(); })) return t('modpack.err_name_exists');
    return '';
}

function modpackStartInstall() {
    if (!_modpackState || _modpackState.installing) return;
    var overwrite = !!document.getElementById('modpackModeOverwrite').checked;
    var payload;
    if (overwrite) {
        var existingSelect = document.getElementById('modpackExistingSelect');
        var chosen = existingSelect ? existingSelect.value : '';
        if (!chosen) {
            showModpackLocationError(t('modpack.err_no_existing'));
            return;
        }
        payload = { mode: 'overwrite', packName: chosen };
    } else {
        var nameInput = document.getElementById('modpackNewName');
        var name = (nameInput ? nameInput.value : '').trim();
        var error = validateModpackName(name);
        if (error) {
            showModpackLocationError(error);
            return;
        }
        payload = { mode: 'new', packName: name };
    }

    clearModpackLocationError();
    _modpackState.installing = true;
    _modpackState.cancelling = false;
    _modpackState.lastPayload = payload;
    var installBtn = document.getElementById('modpackInstallBtn');
    if (installBtn) installBtn.disabled = true;
    send('modpackInstall', Object.assign({ requestId: _modpackState.requestId }, payload));
}

function modpackShowProgressBasics(packName) {
    var packEl = document.getElementById('modpackProgressPack');
    if (packEl) packEl.textContent = packName || '';
    var pctEl = document.getElementById('modpackProgressPercent');
    if (pctEl) pctEl.textContent = '0%';
    var fill = document.getElementById('modpackProgressFill');
    if (fill) fill.style.width = '0%';
    var track = document.getElementById('modpackProgressTrack');
    if (track) track.classList.add('indeterminate');
    var stageEl = document.getElementById('modpackProgressStage');
    if (stageEl) stageEl.textContent = modpackStageLabel('preparing_loader');
    var cancelBtn = document.getElementById('modpackCancelInstallBtn');
    if (cancelBtn) {
        cancelBtn.disabled = false;
        cancelBtn.textContent = t('modpack.cancel_install');
    }
}

function onModpackAccepted(data) {
    if (!_modpackState || data.requestId !== _modpackState.requestId) return;
    _modpackState.installing = true;
    _modpackState.cancelling = false;
    modpackShowProgressBasics(data.packName || '');
    setModpackStep('progress');
}

function onModpackProgress(data) {
    if (!_modpackState || data.requestId !== _modpackState.requestId) return;
    if (_modpackState.step !== 'progress') setModpackStep('progress');
    var pct = isFinite(+data.percent) ? Math.max(0, Math.min(100, +data.percent)) : 0;
    var indeterminate = !!data.indeterminate;
    var pctEl = document.getElementById('modpackProgressPercent');
    if (pctEl) pctEl.textContent = Math.round(pct) + '%';
    var fill = document.getElementById('modpackProgressFill');
    if (fill) fill.style.width = indeterminate ? '' : pct + '%';
    var track = document.getElementById('modpackProgressTrack');
    if (track) track.classList.toggle('indeterminate', indeterminate);
    var stageEl = document.getElementById('modpackProgressStage');
    if (stageEl) stageEl.textContent = modpackStageLabel(data.stage || 'installing');
    if (data.packName) {
        var packEl = document.getElementById('modpackProgressPack');
        if (packEl) packEl.textContent = data.packName;
    }
}

function onModpackRejected(data) {
    if (!_modpackState || data.requestId !== _modpackState.requestId) return;
    _modpackState.installing = false;
    var installBtn = document.getElementById('modpackInstallBtn');
    if (installBtn) installBtn.disabled = false;
    if (_modpackState.step === 'progress') {
        var errEl = document.getElementById('modpackErrorText');
        if (errEl) errEl.textContent = data.message || '';
        setModpackStep('error');
    } else {
        showModpackLocationError(data.message || t('modpack.err_install'));
    }
}

function onModpackError(data) {
    if (!_modpackState || data.requestId !== _modpackState.requestId) return;
    _modpackState.installing = false;
    _modpackState.cancelling = false;
    var errEl = document.getElementById('modpackErrorText');
    if (errEl) errEl.textContent = data.message || t('modpack.err_install');
    setModpackStep('error');
}

function onModpackCancelled(data) {
    if (_modpackState && data.requestId !== _modpackState.requestId) return;
    modpackCloseModal();
}

function onModpackInstalled(data) {
    applyModpackSelection(data.packName || '');
    modpackCloseModal();
}

function applyModpackSelection(packName) {
    var cb = document.getElementById('useModsCheckbox');
    var sel = document.getElementById('modPackSelect');
    if (cb) cb.checked = true;
    if (sel) {
        sel.disabled = false;
        var found = Array.prototype.some.call(sel.options, function (o) { return o.value === packName; });
        if (found) sel.value = packName;
    }
    if (typeof updateModStatusPill === 'function') updateModStatusPill();
    if (typeof syncSettingsModPackOptions === 'function') syncSettingsModPackOptions();
    if (sel && sel.value !== packName) {
        send('getModPacks', {});
        setTimeout(function () {
            if (sel.value !== packName) {
                var has = Array.prototype.some.call(sel.options, function (o) { return o.value === packName; });
                if (has) sel.value = packName;
                if (typeof syncSettingsModPackOptions === 'function') syncSettingsModPackOptions();
            }
        }, 300);
    }
}

function modpackBackToPrompt() {
    if (!_modpackState || _modpackState.installing) return;
    clearModpackLocationError();
    var installBtn = document.getElementById('modpackInstallBtn');
    if (installBtn) installBtn.disabled = false;
    setModpackStep('prompt');
}

function modpackRetry() {
    if (!_modpackState || !_modpackState.lastPayload || _modpackState.installing) return;
    _modpackState.installing = true;
    _modpackState.cancelling = false;
    modpackShowProgressBasics(_modpackState.lastPayload.packName || '');
    setModpackStep('progress');
    send('modpackInstall', Object.assign({ requestId: _modpackState.requestId }, _modpackState.lastPayload));
}

function modpackCancelInstall() {
    if (!_modpackState || !_modpackState.installing || _modpackState.cancelling) return;
    _modpackState.cancelling = true;
    var btn = document.getElementById('modpackCancelInstallBtn');
    if (btn) {
        btn.disabled = true;
        btn.textContent = t('modpack.cancelling');
    }
    send('modpackCancel', { requestId: _modpackState.requestId });
}

function modpackDecline() {
    if (!_modpackState) {
        modpackCloseModal();
        return;
    }
    if (_modpackState.installing) return;
    var requestId = _modpackState.requestId;
    var dontAskEl = document.getElementById('modpackDontAsk');
    var dontAsk = !_modpackState.required && !!(dontAskEl && dontAskEl.checked);
    modpackCloseModal();
    send('modpackDecline', { requestId: requestId, dontAsk: dontAsk });
}

document.addEventListener('keydown', function (e) {
    if (e.key !== 'Escape') return;
    var backdrop = document.getElementById('modpackModalBackdrop');
    if (!backdrop || backdrop.style.display === 'none') return;
    if (_modpackState && _modpackState.installing) return;
    e.preventDefault();
    modpackDecline();
});
