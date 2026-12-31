var profileGreetings = [
    'Welcome, {name}',
    'Welcome back, {name}',
    'Hello, {name}',
    'Good to see you, {name}',
    'Nice to see you again, {name}',
    '{name}, welcome',
    '{name}, you have returned',
    'Greetings, {name}',
    'It is good to see you, {name}',
    '{name} has logged in',
];

var currentGreetingTemplate = null;

var _launcherColor = 'yellow';
var _lastLightLauncherColor = 'yellow';
try {
    var _storedLauncherColor = localStorage.getItem('cypress_color');
    if (_storedLauncherColor === 'white' || _storedLauncherColor === 'black' || _storedLauncherColor === 'yellow')
        _launcherColor = _storedLauncherColor;
    var _storedLastLightColor = localStorage.getItem('cypress_last_light_color');
    if (_storedLastLightColor === 'white' || _storedLastLightColor === 'yellow')
        _lastLightLauncherColor = _storedLastLightColor;
    else if (_launcherColor !== 'black')
        _lastLightLauncherColor = _launcherColor;
} catch(e) {}

function pickGreeting() {
    currentGreetingTemplate = profileGreetings[Math.floor(Math.random() * profileGreetings.length)];
}

function getProfileGreeting(name) {
    if (!currentGreetingTemplate) pickGreeting();
    return currentGreetingTemplate.replace('{name}', name || 'Stranger');
}

// full refresh, re-rolls greeting and updates avatar + text everywhere
function updateProfileWidget() {
    pickGreeting();
    syncProfileDisplay();
}

// just syncs the display text without re-rolling
function syncProfileDisplay() {
    var name = document.getElementById('username').value || '';
    var avatar = document.getElementById('profileAvatar');
    var greeting = document.getElementById('profileGreeting');
    var cardAvatar = document.getElementById('profileCardAvatar');
    var cardGreeting = document.getElementById('profileCardGreeting');
    var initial = name ? name.charAt(0).toUpperCase() : '?';
    var greetText = getProfileGreeting(name);
    if (avatar && !avatar.querySelector('img')) avatar.textContent = initial;
    if (greeting) greeting.textContent = greetText;
    if (cardAvatar && !cardAvatar.querySelector('img')) cardAvatar.textContent = initial;
    if (cardGreeting) cardGreeting.textContent = greetText;
}

function onProfileFieldChanged() {
    syncProfileDisplay();
    send('saveProfile', {
        username: document.getElementById('username').value,
        fov: document.getElementById('fov').value,
        additionalArgs: document.getElementById('additionalArgs').value
    });
}

function onDarkModeToggled(enabled) {
    applyLauncherColor(enabled ? 'black' : _lastLightLauncherColor);
    send('saveProfile', {
        username: document.getElementById('username').value,
        fov: document.getElementById('fov').value,
        additionalArgs: document.getElementById('additionalArgs').value,
        darkMode: enabled,
        launcherColor: _launcherColor
    });
}

function normalizeLauncherColorChoice(color) {
    return (color === 'white' || color === 'black') ? color : 'yellow';
}

function applyLauncherColor(color) {
    color = normalizeLauncherColorChoice(color);
    _launcherColor = color;
    if (color !== 'black') _lastLightLauncherColor = color;
    document.body.classList.toggle('dark-mode', color === 'black');
    document.body.classList.toggle('theme-white', color === 'white');
    var toggle = document.getElementById('darkModeToggle');
    if (toggle) toggle.checked = color === 'black';
    try {
        localStorage.setItem('cypress_color', color);
        localStorage.setItem('cypress_dark', color === 'black' ? '1' : '0');
        localStorage.setItem('cypress_last_light_color', _lastLightLauncherColor);
    } catch(e) {}
    if (typeof launcherSettings !== 'undefined' && launcherSettings) launcherSettings.color = color;
    if (typeof syncLauncherColorUi === 'function') syncLauncherColorUi(color);
}

function applyDarkMode(enabled) {
    applyLauncherColor(enabled ? 'black' : _lastLightLauncherColor);
}
