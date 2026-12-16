// Training mode (Components/Pages/TrainingPage.razor): the timer, its sound signals and the answer lock.
// Nothing reaches the server before the lock: the running timer and the draft live in localStorage
// under "qh-training:{user}:{questionId}" (a hash of the user, so a shared browser never resumes one
// user's draft as another's), and a reload resumes where it was. The lock is the page's own form
// (a plain POST); the server answers with the locked page. The countdown runs from wall-clock
// timestamps, so a throttled background tab or a sleeping phone still ends on time.
// Своя гра: 7 s to press «Відповідаю» (the game's button), then 10 s to type; «Пас» or no press is a
// pass (0 points), a press commits to an answer (right +value, wrong or blank −value).
(function () {
    'use strict';

    var STORAGE_PREFIX = 'qh-training:';
    var MUTED_KEY = 'qh-training-muted';
    var TICK_MS = 200;
    var RING_LENGTH = 2 * Math.PI * 54;

    function read(key) {
        try {
            var value = localStorage.getItem(key);
            return value ? JSON.parse(value) : null;
        } catch (e) {
            return null;
        }
    }

    function write(key, value) {
        try {
            localStorage.setItem(key, JSON.stringify(value));
        } catch (e) { /* private mode, full storage: the timer still runs, it just won't survive a reload */ }
    }

    function remove(key) {
        try {
            localStorage.removeItem(key);
        } catch (e) { /* nothing to clean */ }
    }

    // A page restored from the back-forward cache shows a stale state (an answer may be locked since): reload it
    window.addEventListener('pageshow', function (event) {
        if (event.persisted) location.reload();
    });

    // The locked page of a question: its timer state is no longer needed
    var locked = document.querySelector('[data-locked-question]');
    if (locked) {
        remove(STORAGE_PREFIX + locked.getAttribute('data-user') + ':' + locked.getAttribute('data-locked-question'));
    }

    // 18+: one confirmation per package for the session, not one per question (each question is a page)
    var adult = document.querySelector('.adult-blur-wrapper[data-package-id]');
    if (adult) {
        var adultKey = 'qh-training-adult:' + adult.getAttribute('data-package-id');
        try {
            if (sessionStorage.getItem(adultKey) === '1') adult.classList.remove('blurred');
        } catch (e) { /* stays blurred */ }
        var overlay = adult.querySelector('.adult-reveal-overlay');
        if (overlay) {
            overlay.addEventListener('click', function () {
                try {
                    sessionStorage.setItem(adultKey, '1');
                } catch (e) { /* this page only */ }
            });
        }
    }

    var timerEl = document.getElementById('training-timer');
    var form = document.getElementById('training-form');
    if (!timerEl || !form) return;

    var key = STORAGE_PREFIX + timerEl.getAttribute('data-user') + ':' + timerEl.getAttribute('data-question-id');
    var phasesByPreset = JSON.parse(timerEl.getAttribute('data-phases'));
    var secondsEl = timerEl.querySelector('[data-role="seconds"]');
    var phaseEl = timerEl.querySelector('[data-role="phase"]');
    var ring = timerEl.querySelector('.training-ring-progress');
    var startBtn = timerEl.querySelector('[data-action="start"]');
    var pauseBtn = timerEl.querySelector('[data-action="pause"]');
    var muteBtn = timerEl.querySelector('[data-action="mute"]');
    var presetButtons = Array.prototype.slice.call(timerEl.querySelectorAll('button[data-preset]'));
    var isShvager = timerEl.getAttribute('data-game') === 'shvager';
    var pressBtn = timerEl.querySelector('[data-action="press"]');
    var passBtn = timerEl.querySelector('[data-action="pass"]');
    var submitBtn = form.querySelector('button[type="submit"]');
    var pressedInput = form.querySelector('input[name="pressed"]');
    var timerInput = form.querySelector('input[name="timer"]');
    var partRows = Array.prototype.slice.call(form.querySelectorAll('[data-part]'));
    var inputs = partRows.map(function (row) { return row.querySelector('input'); });

    var state = read(key) || {
        preset: timerEl.getAttribute('data-preset'),
        startedAt: null,   // ms since epoch
        pausedAt: null,    // ms since epoch while paused
        pausedMs: 0,       // total time spent paused
        pressedAt: null,   // Своя гра: elapsed ms when «Відповідаю» was pressed
        partsStarted: 0,   // ЩДК duplet/blitz: mini-questions whose time has started
        atGate: false,     // ЩДК duplet/blitz: stopped after a mini-question's time, until «Старт» for the next
        parts: [],
        submitted: false
    };
    if (!phasesByPreset[state.preset]) state.preset = timerEl.getAttribute('data-preset');

    var tickHandle = null;
    var lastPhase = -1;
    var submitting = false;

    function save() {
        write(key, state);
    }

    function phases() {
        return phasesByPreset[state.preset];
    }

    function isPressed() {
        return state.pressedAt != null;
    }

    function elapsedMs() {
        if (state.startedAt == null) return 0;
        var end = state.pausedAt != null ? state.pausedAt : Date.now();
        return Math.max(0, end - state.startedAt - state.pausedMs);
    }

    // ЩДК: the discussion phases (one per answer field) and where the k-th of them ends
    function discussionCount() {
        return phases().length - 1;
    }

    function boundaryMs(k) {
        return phases().slice(0, k).reduce(function (sum, s) { return sum + s * 1000; }, 0);
    }

    // ЩДК duplet/blitz: the minute counts down from 60 and stops when a mini-question's time is up (at 30; at 40
    // and 20), as at a game, where the host then reads the next one; «Старт» starts its time. The clock is pinned at
    // the boundary itself, however late the tick (or a sleeping phone) notices it. True when it stopped now.
    function checkGate() {
        if (isShvager || state.startedAt == null || state.pausedAt != null || state.atGate) return false;
        var started = state.partsStarted || 1;
        if (started >= discussionCount()) return false;
        var boundary = boundaryMs(started);
        if (elapsedMs() < boundary) return false;
        state.partsStarted = started;
        state.pausedAt = state.startedAt + state.pausedMs + boundary;
        state.atGate = true;
        save();
        return true;
    }

    // Which phase the elapsed time is in, and how much of it is left; index = phases().length once over
    function position(elapsed) {
        var list = phases();
        if (isShvager) {
            // Phase 1 starts at the press, not after the full 7 s
            var pressMs = list[0] * 1000;
            var answerMs = list[1] * 1000;
            if (!isPressed()) {
                return elapsed < pressMs
                    ? { index: 0, remaining: pressMs - elapsed, length: pressMs }
                    : { index: 2, remaining: 0, length: 1 };
            }
            var end = state.pressedAt + answerMs;
            return elapsed < end
                ? { index: 1, remaining: end - elapsed, length: answerMs }
                : { index: 2, remaining: 0, length: 1 };
        }

        var start = 0;
        for (var i = 0; i < list.length; i++) {
            var length = list[i] * 1000;
            if (elapsed < start + length) {
                return { index: i, remaining: start + length - elapsed, length: length };
            }
            start += length;
        }
        return { index: list.length, remaining: 0, length: 1 };
    }

    // --- Sound: short beeps from Web Audio, no files. iOS lets audio start only inside a tap,
    // so the context is created by «Старт» (or by the first tap after a reload).
    var audio = null;
    var muted = false;
    try {
        muted = localStorage.getItem(MUTED_KEY) === '1';
    } catch (e) { /* default: sound on */ }

    function ensureAudio() {
        var Context = window.AudioContext || window.webkitAudioContext;
        if (!Context) return;
        try {
            if (!audio) audio = new Context();
            if (audio.state === 'suspended') audio.resume();
        } catch (e) {
            audio = null;
        }
    }

    function beep(long) {
        if (muted || !audio) return;
        try {
            var now = audio.currentTime;
            var duration = long ? 0.9 : 0.25;
            var oscillator = audio.createOscillator();
            var gain = audio.createGain();
            oscillator.type = 'sine';
            oscillator.frequency.value = long ? 660 : 880;
            gain.gain.setValueAtTime(0.0001, now);
            gain.gain.exponentialRampToValueAtTime(0.3, now + 0.02);
            gain.gain.exponentialRampToValueAtTime(0.0001, now + duration);
            oscillator.connect(gain);
            gain.connect(audio.destination);
            oscillator.start(now);
            oscillator.stop(now + duration + 0.05);
        } catch (e) { /* no sound is not an error */ }
    }

    function renderMute() {
        muteBtn.setAttribute('aria-pressed', muted ? 'true' : 'false');
        var label = muted ? 'Увімкнути звук' : 'Вимкнути звук';
        muteBtn.title = label;
        muteBtn.setAttribute('aria-label', label);
        muteBtn.querySelector('[data-role="sound-on"]').hidden = muted;
        muteBtn.querySelector('[data-role="sound-off"]').hidden = !muted;
    }

    // --- Rendering

    function phaseText(index) {
        var list = phases();
        if (index >= list.length) return 'Час вийшов';
        if (isShvager) return index === 0 ? 'Натисніть «Відповідаю», якщо знаєте відповідь' : 'Ваша відповідь';
        if (index === list.length - 1) return 'Запис відповіді';
        var questions = list.length - 1;
        return questions > 1 ? 'Обговорення: запитання ' + (index + 1) + ' з ' + questions : 'Обговорення';
    }

    function render() {
        var list = phases();
        var started = state.startedAt != null;
        var elapsed = elapsedMs();
        var pos = position(elapsed);

        // ЩДК: the discussion is one minute counting down (60 → 30 → 0 in a duplet), then 10 s of writing.
        // Своя гра and the writing phase count their own phase.
        var seconds, fraction;
        if (isShvager || (started && pos.index >= discussionCount())) {
            seconds = started ? Math.ceil(pos.remaining / 1000) : list[0];
            fraction = started ? pos.remaining / pos.length : 1;
        } else {
            var discussion = boundaryMs(discussionCount());
            var left = Math.max(0, discussion - elapsed);
            seconds = Math.ceil(left / 1000);
            fraction = left / discussion;
        }
        secondsEl.textContent = String(seconds);
        ring.style.strokeDasharray = RING_LENGTH.toFixed(1);
        ring.style.strokeDashoffset = (RING_LENGTH * (1 - fraction)).toFixed(1);

        if (!started) {
            phaseEl.textContent = 'Натисніть «Старт», коли прочитаєте запитання';
        } else if (state.atGate) {
            var next = (state.partsStarted || 1) + 1;
            phaseEl.textContent = 'Час на запитання ' + (next - 1) + ' вийшов. Прочитайте запитання ' + next + ' і натисніть «Старт»';
        } else if (state.pausedAt != null) {
            phaseEl.textContent = 'Пауза · ' + phaseText(pos.index);
        } else {
            phaseEl.textContent = phaseText(pos.index);
        }

        timerEl.classList.toggle('running', started && state.pausedAt == null);
        timerEl.classList.toggle('paused', state.pausedAt != null && !state.atGate);
        timerEl.classList.toggle('writing', started && pos.index === list.length - 1);

        // Handed in (the post may still be on its way, or never landed): the clock and the presets are done
        var handedIn = state.submitted;
        if (handedIn && !submitting) phaseEl.textContent = 'Відповідь не надіслано — натисніть «Здати відповідь»';

        // «Старт» starts the question, and in a duplet or blitz each next mini-question
        startBtn.hidden = (started && !state.atGate) || handedIn;
        pauseBtn.hidden = !started || handedIn || state.atGate;
        pauseBtn.querySelector('[data-role="pause-label"]').hidden = state.pausedAt != null;
        pauseBtn.querySelector('[data-role="resume-label"]').hidden = state.pausedAt == null;
        presetButtons.forEach(function (button) {
            var active = button.getAttribute('data-preset') === state.preset;
            button.classList.toggle('active', active);
            button.setAttribute('aria-pressed', active ? 'true' : 'false');
            button.disabled = started || handedIn;
        });

        if (isShvager) {
            // The answer field opens with the press; before it, only «Відповідаю» or «Пас»
            var canPress = started && !isPressed() && !handedIn && state.pausedAt == null && pos.index === 0;
            pressBtn.hidden = !canPress;
            passBtn.hidden = !canPress;
            inputs[0].disabled = !isPressed();
            submitBtn.hidden = !isPressed() && !handedIn; // a handed-in pass that never landed is sent again with it
            pressedInput.value = isPressed() ? 'true' : 'false';
        }
    }

    function applyPreset() {
        var count = phases().length - 1; // one answer field per discussed question
        timerInput.value = state.preset;
        form.setAttribute('data-parts', String(count));
        partRows.forEach(function (row, i) {
            row.hidden = i >= count;
            inputs[i].disabled = i >= count; // disabled fields are not posted
        });
    }

    function visibleInputs() {
        return inputs.filter(function (input) { return !input.disabled; });
    }

    // --- The lock

    function submit() {
        if (submitting) return;
        submitting = true;
        state.submitted = true;
        save();
        stopTicking();
        visibleInputs().forEach(function (input) { input.readOnly = true; }); // read-only fields are still posted
        render();
        form.submit();
    }

    function timeUp() {
        if (submitting) return;
        if (isShvager && !isPressed()) pressedInput.value = 'false'; // no press in time: a pass
        visibleInputs().forEach(function (input) { input.readOnly = true; });
        beep(true);
        // Let the final signal sound before the page moves on
        setTimeout(submit, muted || !audio ? 0 : 700);
        stopTicking();
    }

    function tick() {
        if (checkGate()) {
            // A mini-question's time is up: the clock waits for «Старт» on the next one
            stopTicking();
            lastPhase = position(elapsedMs()).index;
            beep(false);
            render();
            return;
        }
        var pos = position(elapsedMs());
        if (pos.index !== lastPhase) {
            if (lastPhase >= 0 && pos.index < phases().length) beep(false); // the writing time (or a Своя гра press)
            lastPhase = pos.index;
        }
        render();
        if (pos.index >= phases().length) timeUp();
    }

    function startTicking() {
        if (tickHandle == null) tickHandle = setInterval(tick, TICK_MS);
    }

    function stopTicking() {
        if (tickHandle != null) {
            clearInterval(tickHandle);
            tickHandle = null;
        }
    }

    // --- Controls

    startBtn.addEventListener('click', function () {
        ensureAudio();
        var desktop = window.matchMedia && window.matchMedia('(pointer: fine)').matches;
        if (state.atGate) {
            // The next mini-question of a duplet or blitz: its time starts now
            state.pausedMs += Date.now() - state.pausedAt;
            state.pausedAt = null;
            state.atGate = false;
            state.partsStarted = (state.partsStarted || 1) + 1;
            save();
            lastPhase = position(elapsedMs()).index;
            beep(false);
            render();
            startTicking();
            var field = visibleInputs()[state.partsStarted - 1];
            if (desktop && field) field.focus();
            return;
        }
        state.startedAt = Date.now();
        state.pausedAt = null;
        state.pausedMs = 0;
        state.partsStarted = 1;
        state.atGate = false;
        save();
        lastPhase = 0;
        beep(false);
        render();
        startTicking();
        // Focus the answer (Своя гра: the button) on a desktop; on a phone the keyboard would cover the question
        if (desktop) {
            if (isShvager) pressBtn.focus();
            else visibleInputs()[0].focus();
        }
    });

    if (isShvager) {
        pressBtn.addEventListener('click', function () {
            if (state.startedAt == null || isPressed() || state.pausedAt != null || submitting) return;
            if (position(elapsedMs()).index !== 0) return;
            ensureAudio();
            state.pressedAt = elapsedMs();
            save();
            lastPhase = 1;
            beep(false);
            render();
            inputs[0].focus(); // now the keyboard is wanted, on a phone too
        });

        passBtn.addEventListener('click', function () {
            if (state.startedAt == null || isPressed() || submitting) return;
            pressedInput.value = 'false';
            submit();
        });
    }

    pauseBtn.addEventListener('click', function () {
        ensureAudio();
        if (state.atGate) return; // stopped between mini-questions: «Старт» goes on
        if (state.pausedAt == null) {
            // A mini-question's time or the whole time is already up and the tick (at most TICK_MS away) hasn't
            // seen it yet: let it act first, or a pause now would keep the clock or the field open
            tick();
            if (state.atGate || position(elapsedMs()).index >= phases().length) return;
        }
        if (state.pausedAt != null) {
            state.pausedMs += Date.now() - state.pausedAt;
            state.pausedAt = null;
            startTicking();
        } else {
            state.pausedAt = Date.now();
            stopTicking();
        }
        save();
        render();
    });

    muteBtn.addEventListener('click', function () {
        muted = !muted;
        try {
            localStorage.setItem(MUTED_KEY, muted ? '1' : '0');
        } catch (e) { /* remembered for this page only */ }
        if (!muted) ensureAudio();
        renderMute();
    });

    presetButtons.forEach(function (button) {
        button.addEventListener('click', function () {
            if (state.startedAt != null || state.submitted) return;
            state.preset = button.getAttribute('data-preset');
            save();
            applyPreset();
            render();
        });
    });

    inputs.forEach(function (input, i) {
        input.addEventListener('input', function () {
            state.parts[i] = input.value;
            save();
        });

        // Enter moves to the next part; in the last part it hands the answer in — never a blank one:
        // a played question can't be replayed, so a stray Enter must not use it up
        input.addEventListener('keydown', function (event) {
            if (event.key !== 'Enter' || event.isComposing || event.keyCode === 229) return;
            event.preventDefault();
            var visible = visibleInputs();
            var at = visible.indexOf(input);
            if (at < visible.length - 1) {
                visible[at + 1].focus();
                return;
            }
            var blank = visible.every(function (field) { return field.value.trim() === ''; });
            if (!blank) submit();
        });
    });

    // «Здати відповідь»: the form posts itself; remember that it was handed in
    form.addEventListener('submit', function () {
        submitting = true;
        state.submitted = true;
        save();
        stopTicking();
        render();
    });

    // Leaving a running question doesn't stop its clock (as at a real game): say so before the page's own links
    // take the user elsewhere. The lock itself happens when the question is opened again after the time is up.
    document.addEventListener('click', function (event) {
        var link = event.target.closest ? event.target.closest('a[href]') : null;
        if (!link || submitting || state.submitted || state.startedAt == null || state.pausedAt != null) return;
        var outcome = isShvager && !isPressed() ? 'це буде пас' : 'буде здано те, що ви встигли ввести';
        var leave = window.confirm('Таймер іде, і він не зупиниться. Якщо повернетеся до цього запитання після того, як вийде час, ' + outcome + '. Піти?');
        if (!leave) event.preventDefault();
    });

    // The first tap after a reload may start the sound a running timer needs
    document.addEventListener('pointerdown', function () {
        if (state.startedAt != null) ensureAudio();
    }, { once: true });

    document.addEventListener('visibilitychange', function () {
        if (!document.hidden && tickHandle != null) tick();
    });

    // The same question open in another tab: follow its clock, press, pause and draft, so a stale tab never hands
    // in for it (Своя гра: a tab that missed the press would post a pass 7 s in)
    window.addEventListener('storage', function (event) {
        if (event.key !== key || submitting) return;
        var fresh = read(key);
        if (!fresh || fresh.submitted) {
            // Handed in or locked there: show what the server has
            stopTicking();
            location.reload();
            return;
        }
        state = fresh;
        inputs.forEach(function (input, i) {
            input.value = typeof state.parts[i] === 'string' ? state.parts[i] : '';
        });
        applyPreset();
        lastPhase = position(elapsedMs()).index;
        render();
        if (state.startedAt != null && state.pausedAt == null) startTicking();
        else stopTicking();
    });

    // --- Start-up: restore the draft and the clock

    inputs.forEach(function (input, i) {
        if (typeof state.parts[i] === 'string') input.value = state.parts[i];
    });
    applyPreset();
    renderMute();

    if (state.submitted) {
        // Handed in before, but the post never landed (offline, an error page, a session that expired): don't post
        // again by itself on every visit — the answer stays as typed, read-only, and the button sends it
        stopTicking();
        visibleInputs().forEach(function (input) { input.readOnly = true; });
        lastPhase = phases().length;
        render();
    } else if (checkGate() || state.atGate) {
        // A duplet or blitz mini-question's time ran out while the page was away: stopped there, as if seen live
        lastPhase = position(elapsedMs()).index;
        render();
    } else if (state.startedAt != null && position(elapsedMs()).index >= phases().length) {
        // Time ran out while the page was away (a closed tab, a sleeping phone): lock what was typed
        lastPhase = phases().length;
        render();
        submit();
    } else {
        lastPhase = position(elapsedMs()).index;
        render();
        if (state.startedAt != null && state.pausedAt == null) startTicking();
    }
})();
