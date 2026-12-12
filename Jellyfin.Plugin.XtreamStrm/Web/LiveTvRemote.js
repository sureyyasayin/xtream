/*
 * Xtream STRM - Canli TV kumanda destegi (Jellyfin web istemcisine eklenir).
 *
 * Canli kanal izlerken:
 *   CH+ / CH-            sonraki / onceki kanal
 *   Yukari / Asagi       sonraki / onceki kanal (yalnizca alt cubuk gizliyken)
 *   Rakamlar             kanal numarasina gec
 *   Yesil                bir onceki kanala don
 *   Kirmizi / Mavi       onceki / sonraki Xtream kategorisinin ilk kanali
 *   Sol ok / Sari        kanal listesi (TV): solda kategoriler, yaninda kanallar
 *
 * Bilgisayarda ayni liste S tusuyla ya da fareyle sol kenardaki dugmeyle, telefon ve tablette
 * ekrana dokununca cikan dugmeyle acilir.
 *
 * Film ya da dizi izlerken (TV):
 *   Yukari / Sari        film listesi (kategoriler, filmler) ya da bolum listesi (sezonlar,
 *                        bolumler; oradan dizi kategorileri). Sol / Sag ileri-geri sarmaya kalir.
 *
 * Arka arkaya basildiginda yalnizca ekrandaki secim degisir; tus birakilinca son
 * secilen kanal acilir (tek baglantili hesapta her ara kanal acilip kapanmasin diye).
 * Kanal, Jellyfin'in kendi "uzaktan oynat" komutuyla acilir; istemciye dokunulmaz.
 */
(function () {
    'use strict';

    if (window.__xtreamLiveRemote) {
        return;
    }
    window.__xtreamLiveRemote = true;

    var cfg = window.__xtreamLiveRemoteCfg || { remote: true, arrows: true, libraryCard: true };

    // Sayfa https ise (or. modemin https alan adi) tarayici saglayicinin http canli yayinini engeller.
    // Sunucu bunu her zaman goremez (ters vekil X-Forwarded-Proto gondermeyebilir); "Secure" cerez
    // yalnizca https istekte gider ve canli yayin o zaman Jellyfin uzerinden verilir. Cerez her
    // tarayicida gitmeyebildigi icin oynatma bilgisi isteginin adresine de isaret eklenir.
    try {
        if (location.protocol === 'https:') {
            document.cookie = 'xtreamHttps=1; path=/; max-age=31536000; Secure; SameSite=Lax';
            markHttpsRequests();
        }
    } catch (e) {
        // Cerez ya da isaret eklenemezse eski davranis surer.
    }

    function markHttpsRequests() {
        var re = /\/(PlaybackInfo|LiveStreams\/Open)(\?|$)/i;
        var mark = function (url) {
            return re.test(url) && url.indexOf('xtreamHttps=') < 0
                ? url + (url.indexOf('?') < 0 ? '?' : '&') + 'xtreamHttps=1'
                : url;
        };

        var origFetch = window.fetch;
        if (typeof origFetch === 'function') {
            window.fetch = function (input, init) {
                if (typeof input === 'string') {
                    input = mark(input);
                } else if (typeof Request !== 'undefined' && input instanceof Request) {
                    var marked = mark(input.url);
                    if (marked !== input.url) {
                        input = new Request(marked, input);
                    }
                }
                return origFetch.call(this, input, init);
            };
        }

        var origOpen = XMLHttpRequest.prototype.open;
        XMLHttpRequest.prototype.open = function (method, url) {
            var args = Array.prototype.slice.call(arguments);
            if (typeof url === 'string') {
                args[1] = mark(url);
            }
            return origOpen.apply(this, args);
        };
    }

    // LG webOS uygulamasi kendini "uzak video oynatamaz" diye tanitir (NativeShell.AppHost.supports
    // 'remotevideo' icin false doner). Jellyfin bu yuzden Xtream (.strm / kanal) adresini oynaticiya
    // vermez, yayini /Videos/{id}/stream ile sunucu uzerinden aktarir; Jellyfin kapaninca yayin kesilir.
    // Burada 'remotevideo' destegi eklenir: oynatici saglayici adresini kendisi acar.
    // webOS uygulamasi NativeShell'i sayfa yuklendikten sonra ekledigi icin atama yakalanir.
    function enableRemoteVideo() {
        function patch(shell) {
            var host = shell && shell.AppHost;
            if (!host || typeof host.supports !== 'function' || host.supports.__xtream) {
                return;
            }
            var original = host.supports;
            var wrapped = function (command) {
                if (command && String(command).toLowerCase() === 'remotevideo') {
                    return true;
                }
                return original.apply(this, arguments);
            };
            wrapped.__xtream = true;
            host.supports = wrapped;
        }

        // Android uygulamasi AppHost'u NativeShell'i atadiktan SONRA ekler; bu yuzden her okumada da bakilir.
        try {
            var current = window.NativeShell;
            Object.defineProperty(window, 'NativeShell', {
                configurable: true,
                enumerable: true,
                get: function () {
                    patch(current);
                    return current;
                },
                set: function (value) {
                    current = value;
                    patch(value);
                }
            });
        } catch (e) {
            patch(window.NativeShell);
        }
    }

    if (cfg.remoteVideo !== false) {
        enableRemoteVideo();
    }
    preferWebPlayer();

    // Jellyfin Android uygulamasi videolari web arayuzunun disindaki kendi oynaticisinda (ExoPlayer)
    // acar; kanal listesi orada cikamaz. Canli kanallar bu yuzden arayuzun icindeki oynaticida acilir.
    // Orada baslamayan, sesi ya da goruntusu cozulemeyen kanal uygulamanin oynaticisina gecer
    // (or. MP2 sesli ya da HEVC kanallar) ve bir hafta dogrudan orada acilir.
    function preferWebPlayer() {
        if (cfg.list === false) {
            return;
        }

        var player = window.ExoPlayer;
        var patch = function (p) {
            if (!p || typeof p.canPlayItem !== 'function' || p.__xtream) {
                return;
            }
            p.__xtream = true;
            var original = p.canPlayItem;
            p.canPlayItem = function (item) {
                if (!original.apply(this, arguments)) {
                    return false;
                }
                if (!isLiveItem(item) || appOnly(item.Id)) {
                    clearInterval(watchTimer);
                    if (onVideoPage()) {
                        leaveVideoPage();
                    }
                    return true;
                }
                watchWebPlayer(item.Id);
                return false;
            };
        };

        try {
            patch(player);
            Object.defineProperty(window, 'ExoPlayer', {
                configurable: true,
                enumerable: true,
                get: function () { return player; },
                set: function (value) {
                    player = value;
                    patch(value);
                }
            });
        } catch (e) {
            // Eski davranis surer: kanal uygulamanin oynaticisinda acilir.
        }
    }

    var APP_ONLY_KEY = 'xtreamAppOnly';
    var appOnlyShort = {};
    var watchTimer = null;

    function readAppOnly() {
        try {
            return JSON.parse(localStorage.getItem(APP_ONLY_KEY)) || {};
        } catch (e) {
            return {};
        }
    }

    /** Kanal uygulamanin oynaticisinda mi acilsin (web oynaticida acilmamisti). */
    function appOnly(id) {
        var now = Date.now();
        return appOnlyShort[id] > now || readAppOnly()[id] > now;
    }

    function markAppOnly(id, lasting) {
        var now = Date.now();
        appOnlyShort[id] = now + 10 * 60 * 1000;
        if (!lasting) {
            return;
        }
        var all = readAppOnly();
        Object.keys(all).forEach(function (k) {
            if (!(all[k] > now)) {
                delete all[k];
            }
        });
        all[id] = now + 7 * 24 * 60 * 60 * 1000;
        try {
            localStorage.setItem(APP_ONLY_KEY, JSON.stringify(all));
        } catch (e) {
            // Yazilamazsa yalnizca bu oturumda hatirlanir.
        }
    }

    /** Uygulamanin oynaticisi arayuzun ustunde acilir; kapaninca altinda bos video sayfasi kalmasin. */
    function leaveVideoPage() {
        var tries = 0;
        var timer = setInterval(function () {
            tries++;
            if (!onVideoPage() || tries > 30) {
                clearInterval(timer);
            } else if (!document.querySelector('video')) {
                clearInterval(timer);
                history.back();
            }
        }, 300);
    }

    /** Hic baslamayan yayinda Jellyfin siyah video katmanini kaldirmiyor; uygulamanin altinda kalmasin. */
    function dropDeadVideo() {
        var box = document.querySelector('.videoPlayerContainer');
        var video = box && box.querySelector('video');
        if (!box || onVideoPage() || (video && video.currentTime > 0)) {
            return;
        }
        if (video) {
            video.removeAttribute('src');
            video.load();
        }
        box.parentNode.removeChild(box);
        document.documentElement.classList.remove('transparentDocument');
        document.body.classList.remove('hide-scroll');
    }

    function openInApp(id) {
        refreshSession().then(function (s) {
            if (!s.id) {
                return;
            }
            var a = api();
            a.ajax({
                type: 'POST',
                url: a.getUrl('Sessions/' + s.id + '/Playing', { playCommand: 'PlayNow', itemIds: id })
            });
        });
    }

    /** Web oynaticisinda acilan kanali izler; acilmazsa uygulamanin oynaticisina gecirir. */
    function watchWebPlayer(id) {
        var began = Date.now();
        var playingSince = 0;
        var pageSeen = false;
        var startHref = location.href;
        // Kanal degisirken eski yayinin videosu bir an daha ekrandadir; onun sayaclari sayilmaz.
        var old = document.querySelector('video');
        var oldSrc = old ? old.currentSrc : '';
        clearInterval(watchTimer);
        watchTimer = setInterval(function () {
            var now = Date.now();
            var video = document.querySelector('video');
            var fresh = video && (video !== old || video.currentSrc !== oldSrc);
            if (onVideoPage()) {
                pageSeen = true;
            }

            if (!playingSince) {
                if (fresh && !video.paused && video.currentTime > 0.5) {
                    playingSince = now;
                } else if (pageSeen && !onVideoPage()) {
                    // Kullanici cikti ya da Jellyfin hata gosterdi: hatada bir sonraki deneme uygulamada.
                    clearInterval(watchTimer);
                    if (dialogOpen()) {
                        markAppOnly(id, false);
                    }
                } else if (!pageSeen && location.href !== startHref) {
                    // Yayin baslamadan baska sayfaya gecildi.
                    clearInterval(watchTimer);
                } else if (now - began > 15000) {
                    // Jellyfin video sayfasina ancak yayin baslayinca gecer; o ana dek video ogesi bekler.
                    clearInterval(watchTimer);
                    if (onVideoPage() || video) {
                        markAppOnly(id, false);
                        openInApp(id);
                        if (!pageSeen) {
                            setTimeout(dropDeadVideo, 2500);
                        }
                    }
                }
                return;
            }

            if (!video || !onVideoPage()) {
                clearInterval(watchTimer);
                return;
            }
            if (now - playingSince < 4000) {
                return;
            }

            clearInterval(watchTimer);
            var audio = video.webkitAudioDecodedByteCount;
            var picture = video.webkitVideoDecodedByteCount;
            if ((audio === 0 && picture > 0) || (picture === 0 && audio > 0)) {
                markAppOnly(id, true);
                openInApp(id);
            }
        }, 500);
    }

    var ZAP_DELAY = 650;
    var DIGIT_DELAY = 1600;
    var CHANNEL_CACHE_MS = 10 * 60 * 1000;
    var SESSION_MAX_AGE = 15000;

    var channels = null;
    var channelsAt = 0;
    var channelsLoading = null;

    // Xtream kategorileri ve numara araliklari: [{Name, First, Last}]
    var categories = [];
    var categoriesLoading = Promise.resolve();

    var session = { id: null, itemId: null, isLive: false, at: 0, number: NaN, item: null };
    var refreshing = null;
    var previousId = null;

    var pending = -1;
    var zapTimer = null;
    var digits = '';
    var digitTimer = null;

    var overlay = null;
    var overlayTimer = null;
    var lastHref = '';
    var lastVideo = false;
    var routeTimers = [];

    function api() {
        return window.ApiClient;
    }

    function onVideoPage() {
        var re = /\/video(\?|$)/;
        return re.test(location.hash || '') || re.test(location.pathname || '');
    }

    function getJson(path, query) {
        var a = api();
        return a.ajax({ type: 'GET', url: a.getUrl(path, query), dataType: 'json' });
    }

    // "Xtream Canli TV" klasor gorunumu (Jellyfin kanali): oradan acilan kanallar da canli sayilir.
    var folderChannelId = null;
    var folderLookup = null;

    // "Xtream Filmler" / "Xtream Diziler" kutulari: ogeye tiklaninca kutuphanedeki kart acilir.
    var catalogChannelIds = {};

    function loadFolderChannelId() {
        if (folderLookup) {
            return folderLookup;
        }

        folderLookup = getJson('Channels', { UserId: api().getCurrentUserId() }).then(function (r) {
            ((r && r.Items) || []).forEach(function (c) {
                if (c.Name === 'Xtream Canlı TV') {
                    folderChannelId = c.Id;
                } else if (c.Name === 'Xtream Filmler' || c.Name === 'Xtream Diziler') {
                    catalogChannelIds[c.Id] = true;
                }
            });
            return folderChannelId;
        }, function () {
            folderLookup = null;
            return null;
        });
        return folderLookup;
    }

    function isFolderItem(item) {
        return !!item && !!folderChannelId && item.ChannelId === folderChannelId;
    }

    function isLiveItem(item) {
        return !!item && (item.Type === 'TvChannel' || item.Type === 'LiveTvChannel' || (item.Type === 'Program' && !!item.ChannelId) || isFolderItem(item));
    }

    /** Klasor gorunumundeki adlar "101 · KANAL" bicimindedir. */
    function numberFromName(name) {
        var m = /^(\d+) · /.exec(name || '');
        return m ? parseInt(m[1], 10) : NaN;
    }

    function refreshSession() {
        var a = api();
        if (!a || typeof a.deviceId !== 'function') {
            return Promise.resolve(session);
        }

        if (refreshing) {
            return refreshing;
        }

        refreshing = loadFolderChannelId().then(function () {
            return getJson('Sessions', { deviceId: a.deviceId() });
        }).then(function (list) {
            var s = null;
            (list || []).forEach(function (x) {
                if (!s || (x.NowPlayingItem && !s.NowPlayingItem)) {
                    s = x;
                }
            });

            var item = s && s.NowPlayingItem;
            session.id = s ? s.Id : null;
            session.item = item || null;
            session.isLive = isLiveItem(item);
            session.itemId = session.isLive ? (item.Type === 'Program' ? item.ChannelId : item.Id) : null;
            session.number = isFolderItem(item) ? numberFromName(item.Name) : NaN;
            session.at = Date.now();
            refreshing = null;
            return session;
        }, function () {
            refreshing = null;
            return session;
        });

        return refreshing;
    }

    function channelNumber(c) {
        var n = parseFloat(c.ChannelNumber);
        return isNaN(n) ? Infinity : n;
    }

    function compareChannels(x, y) {
        var a = channelNumber(x);
        var b = channelNumber(y);
        if (a !== b) {
            return a < b ? -1 : 1;
        }

        return String(x.SortName || x.Name || '').localeCompare(String(y.SortName || y.Name || ''));
    }

    function loadChannels() {
        if (channels && Date.now() - channelsAt < CHANNEL_CACHE_MS) {
            return Promise.resolve(channels);
        }

        if (channelsLoading) {
            return channelsLoading;
        }

        var a = api();
        channelsLoading = getJson('LiveTv/Channels', {
            UserId: a.getCurrentUserId(),
            EnableImages: true,
            EnableImageTypes: 'Primary',
            ImageTypeLimit: 1,
            EnableUserData: true,
            AddCurrentProgram: false
        }).then(function (r) {
            var items = ((r && r.Items) || []).slice();
            items.sort(compareChannels);
            channels = items;
            channelsAt = Date.now();
            channelsLoading = null;

            // Kategoriler istege bagli: alinamazsa yalnizca kategori ozellikleri calismaz.
            categoriesLoading = getJson('XtreamStrm/LiveCategories').then(function (c) {
                categories = Array.isArray(c) ? c : [];
            }, function () { });
            return channels;
        }, function (err) {
            channelsLoading = null;
            throw err;
        });

        return channelsLoading;
    }

    function indexOfChannel(list, id) {
        for (var i = 0; i < list.length; i++) {
            if (list[i].Id === id) {
                return i;
            }
        }

        return -1;
    }

    function findByNumber(list, text) {
        var want = parseFloat(text);
        for (var i = 0; i < list.length; i++) {
            if (String(list[i].ChannelNumber) === text || parseFloat(list[i].ChannelNumber) === want) {
                return list[i];
            }
        }

        return null;
    }

    function categoryIndex(number) {
        for (var i = 0; i < categories.length; i++) {
            if (number >= categories[i].First && number <= categories[i].Last) {
                return i;
            }
        }

        return -1;
    }

    function label(ch) {
        return (ch.ChannelNumber ? ch.ChannelNumber + '   ' : '') + (ch.Name || '');
    }

    function show(ch) {
        var ci = categoryIndex(channelNumber(ch));
        showText(label(ch), false, ci >= 0 ? categories[ci].Name : '');
    }

    function showText(text, sticky, sub) {
        if (!overlay || !document.body.contains(overlay)) {
            overlay = document.createElement('div');
            overlay.setAttribute('aria-live', 'polite');
            overlay.style.cssText = [
                'position:fixed', 'top:6%', 'right:4%', 'z-index:2147483647',
                'padding:.5em 1em', 'border-radius:.35em', 'background:rgba(0,0,0,.8)',
                'color:#fff', 'font-size:2.4em', 'font-weight:600', 'line-height:1.3',
                'max-width:60%', 'white-space:nowrap', 'overflow:hidden', 'text-overflow:ellipsis',
                'pointer-events:none', 'opacity:0', 'transition:opacity .2s'
            ].join(';');
            document.body.appendChild(overlay);
        }

        overlay.style.fontSize = oneColumn() ? '1.25em' : '2.4em';
        overlay.style.maxWidth = oneColumn() ? '80%' : '60%';
        overlay.textContent = '';
        if (sub) {
            var small = document.createElement('div');
            small.style.cssText = 'font-size:.5em;font-weight:500;opacity:.75;overflow:hidden;text-overflow:ellipsis';
            small.textContent = sub;
            overlay.appendChild(small);
        }

        var main = document.createElement('div');
        main.style.cssText = 'overflow:hidden;text-overflow:ellipsis';
        main.textContent = text;
        overlay.appendChild(main);
        overlay.style.opacity = '1';
        clearTimeout(overlayTimer);
        if (!sticky) {
            overlayTimer = setTimeout(function () {
                overlay.style.opacity = '0';
            }, 2500);
        }
    }

    function playChannel(ch) {
        if (!ch || ch.Id === session.itemId) {
            return;
        }

        var start = session.id ? Promise.resolve(session) : refreshSession();
        start.then(function (s) {
            if (!s.id) {
                showText('Kanal değiştirilemedi');
                return;
            }

            var cur = channels ? currentIndex(channels) : -1;
            previousId = cur >= 0 ? channels[cur].Id : s.itemId;
            s.itemId = ch.Id;
            s.number = NaN;
            markWatched(ch);
            var a = api();
            a.ajax({
                type: 'POST',
                url: a.getUrl('Sessions/' + s.id + '/Playing', { playCommand: 'PlayNow', itemIds: ch.Id })
            }).then(null, function () {
                showText('Kanal açılamadı: ' + (ch.Name || ''));
            });

            // Yeni kanal oynamaya basladiktan sonra durumu dogrula.
            setTimeout(refreshSession, 5000);
        });
    }

    /** Secimi gosterir; tuslar birakilinca (ZAP_DELAY) secili kanal acilir. */
    function moveTo(list, idx) {
        pending = idx;
        show(list[idx]);
        clearTimeout(zapTimer);
        zapTimer = setTimeout(function () {
            var i = pending;
            pending = -1;
            if (i >= 0 && channels && channels[i]) {
                playChannel(channels[i]);
            }
        }, ZAP_DELAY);
    }

    function currentIndex(list) {
        if (pending >= 0) {
            return pending;
        }

        var i = indexOfChannel(list, session.itemId);
        if (i < 0 && !isNaN(session.number)) {
            // Klasor gorunumunden acilmis: Canli TV'deki ayni numarali kanal.
            for (var j = 0; j < list.length; j++) {
                if (channelNumber(list[j]) === session.number) {
                    return j;
                }
            }
        }

        return i;
    }

    function zap(dir) {
        loadChannels().then(function (list) {
            if (!list.length) {
                return;
            }

            var base = currentIndex(list);
            if (base < 0) {
                base = dir > 0 ? -1 : 0;
            }

            moveTo(list, (base + dir + list.length) % list.length);
        }, function () {
            showText('Kanal listesi alınamadı');
        });
    }

    function jumpCategory(dir) {
        loadChannels().then(function (list) {
            if (!list.length || !categories.length) {
                return;
            }

            var base = currentIndex(list);
            var ci = base >= 0 ? categoryIndex(channelNumber(list[base])) : -1;
            var n = categories.length;
            for (var step = 1; step <= n; step++) {
                var target = ci < 0 ? (dir > 0 ? step - 1 : n - step) : (ci + dir * step + n * step) % n;
                var cat = categories[target];
                for (var i = 0; i < list.length; i++) {
                    var num = channelNumber(list[i]);
                    if (num >= cat.First && num <= cat.Last) {
                        moveTo(list, i);
                        return;
                    }
                }
            }
        });
    }

    function digit(d) {
        clearTimeout(zapTimer);
        pending = -1;
        digits = (digits + d).slice(-4);
        var typed = digits;
        showText(typed + ' _', true);

        loadChannels().then(function (list) {
            if (digits !== typed) {
                return;
            }

            var ch = findByNumber(list, typed);
            showText(ch ? label(ch) : typed + ' _', true);
        });

        clearTimeout(digitTimer);
        digitTimer = setTimeout(function () {
            var want = digits;
            digits = '';
            loadChannels().then(function (list) {
                var ch = findByNumber(list, want);
                if (ch) {
                    show(ch);
                    playChannel(ch);
                } else {
                    showText(want + ': kanal yok');
                }
            });
        }, DIGIT_DELAY);
    }

    function goPrevious() {
        if (!previousId) {
            return;
        }

        loadChannels().then(function (list) {
            var i = indexOfChannel(list, previousId);
            if (i >= 0) {
                show(list[i]);
                playChannel(list[i]);
            }
        });
    }

    function keyName(e) {
        switch (e.keyCode) {
            case 33:
            case 427:
                return 'chup';
            case 34:
            case 428:
                return 'chdown';
            case 38:
                return 'up';
            case 40:
                return 'down';
            case 403:
                return 'red';
            case 404:
                return 'green';
            case 406:
                return 'blue';
            default:
                break;
        }

        if (e.key === 'ChannelUp') {
            return 'chup';
        }

        if (e.key === 'ChannelDown') {
            return 'chdown';
        }

        if (e.keyCode >= 48 && e.keyCode <= 57) {
            return 'd' + (e.keyCode - 48);
        }

        if (e.keyCode >= 96 && e.keyCode <= 105) {
            return 'd' + (e.keyCode - 96);
        }

        return null;
    }

    function osdVisible() {
        var els = document.querySelectorAll('.videoOsdBottom');
        for (var i = 0; i < els.length; i++) {
            var el = els[i];
            if (el.offsetParent !== null && !el.classList.contains('videoOsdBottom-hidden') && !el.classList.contains('hide')) {
                return true;
            }
        }

        return false;
    }

    function dialogOpen() {
        // Jellyfin her acik pencere icin bir .dialogContainer olusturur, kapaninca kaldirir.
        return !!document.querySelector('.dialogContainer');
    }

    function handle(k) {
        if (k === 'chup' || k === 'up') {
            zap(1);
        } else if (k === 'chdown' || k === 'down') {
            zap(-1);
        } else if (k === 'green') {
            goPrevious();
        } else if (k === 'red') {
            jumpCategory(-1);
        } else if (k === 'blue') {
            jumpCategory(1);
        } else if (k.charAt(0) === 'd') {
            digit(k.charAt(1));
        }
    }

    function consume(e) {
        e.preventDefault();
        e.stopPropagation();
        if (e.stopImmediatePropagation) {
            e.stopImmediatePropagation();
        }
    }

    /* ------------------------------------------------------------------------------------------
     * Izlerken ekranin solunda acilan liste: solda gruplar, yaninda secili grubun ogeleri; ogeye
     * basinca (OK ya da tiklama) o acilir.
     *
     *   live      Xtream kategorileri -> kanallar
     *   movies    Xtream kategorileri -> filmler
     *   series    Xtream kategorileri -> diziler (diziye basinca bolumleri gelir)
     *   episodes  sezonlar -> bolumler
     *
     * Kategorilerin ustunde ozel gruplar (g.special) vardir: find (arama), fav (Jellyfin'deki favoriler),
     * recent (son izlenenler); filmde new (son eklenenler); dizide favnew (favorilere gelen bolumler), new (yeni
     * bolum gelenler), newseries (son eklenen diziler). Film ve dizide bunlari sunucu verir (WatchListController), kanallarda burada hesaplanir.
     *
     * Acma   : canli yayinda Sol ok, film ve dizide Yukari ok (alt cubuk gizliyken); hepsinde Sari
     *          tus ya da isaretciyle sol kenardaki dugme. Sol ok filmde geri sardigi icin ona kalir.
     *          Bilgisayarda S tusu (oklar orada ses ve sarma), canli yayinda Sol ok da acar.
     * Gezinme: oklar; CH+ / CH- sayfa sayfa; Kirmizi / Mavi onceki / sonraki grup
     * Favori : satirdaki kalp; kumandada OK'i basili tutma ya da Yesil tus
     * Kapama : Geri, Sari tus, bos alana tiklama; dokunulmazsa LIST_IDLE sonra kendisi
     *
     * TV'de (LG webOS ya da Jellyfin'in TV gorunumu), bilgisayar tarayicisinda, telefon ve
     * tablette (tarayici ya da arayuzu sunucudan alan Jellyfin iOS / Android uygulamasi). Dar
     * ekranda sutunlar yan yana degil, tek tek gorunur.
     * Butun bilgiler Jellyfin'den gelir, saglayiciya istek gitmez. Yalnizca gorunen satirlar cizilir.
     * ---------------------------------------------------------------------------------------- */
    var LIST_IDLE = 30000;
    var FIND_IDLE = 120000;
    var OK_HOLD = 600;
    var RECENT_COUNT = 20;
    var GUIDE_CACHE_MS = 3 * 60 * 1000;

    var list = null;
    var listOpen = false;
    var listColumn = 'cats';
    var listRequest = 0;
    var listGroups = [];
    // Turune gore en son secim: { key: grup, id: oge }. Oge hala izleniyorsa liste ayni grupta acilir.
    var listLast = {};
    // Turune gore arama grubu; yazilan ve bulunanlar liste kapaninca da durur.
    var listFind = {};
    var findRequest = 0;
    var findTimer = null;
    // OK basili tutulunca favori; birakma olayi gelmeyen kumandada OK hemen acar.
    var okTimer = null;
    var okItem = null;
    var okUpSeen = false;
    var listReturnFocus = null;
    var listIdleTimer = null;
    var listFillTimer = null;
    var listGuideTimer = null;
    var listEdge = null;
    var listEdgeTimer = null;
    var listPointer = { x: -1, y: -1 };
    var swallowKeyUp = {};
    var listDragging = false;
    // Cift tiklamanin ikinci tiklamasi alttaki yayina ya da yeni acilan listeye gitmesin.
    var listQuietUntil = 0;

    // Kanal kimligi -> { name, start, end }; guideAt: grubun en son soruldugu an.
    var guide = {};

    var LIST_CSS = [
        '.xsl{position:fixed;top:0;right:0;bottom:0;left:0;z-index:2147483646;visibility:hidden;',
        'color:#fff;font-size:2.5vh;line-height:1.25;cursor:default;-webkit-user-select:none;user-select:none;',
        'transition:visibility 0s linear .22s}',
        '.xsl.xsl-open{visibility:visible;transition-delay:0s}',
        '.xsl *{box-sizing:border-box}',
        '.xsl-panel{position:absolute;top:0;bottom:0;left:0;width:104vh;max-width:100%;display:flex;',
        'opacity:0;transform:translateX(-6vh);transition:transform .22s ease-out,opacity .22s ease-out;',
        'box-shadow:0 0 8vh rgba(0,0,0,.7)}',
        '.xsl-open .xsl-panel{opacity:1;transform:none}',
        '.xsl-col{display:flex;flex-direction:column;min-width:0;height:100%}',
        '.xsl-cats{width:40vh;flex:none;background:rgba(10,12,16,.96)}',
        '.xsl-chans{flex:1 1 0;background:rgba(21,24,31,.93)}',
        '.xsl-head{flex:none;height:11vh;padding:4vh 3vh 0;display:flex;align-items:baseline}',
        '.xsl-title{flex:1 1 0;min-width:0;font-size:3.2vh;font-weight:600}',
        '.xsl-clock{flex:none;margin-left:2vh;font-size:2.6vh;opacity:.75}',
        '.xsl-view{position:relative;flex:1 1 0;min-height:0;overflow:hidden}',
        '.xsl-track{position:absolute;top:0;left:0;right:0;transition:transform .13s ease-out}',
        '.xsl-jump{transition:none}',
        '.xsl-row{position:absolute;left:1.2vh;right:1.2vh;display:flex;align-items:center;',
        'border-radius:.9vh;padding:0 1.8vh}',
        '.xsl-pins{flex:none;margin-bottom:1vh;padding-bottom:.6vh;border-bottom:.15vh solid rgba(255,255,255,.14)}',
        '.xsl-pins .xsl-row{position:relative;margin-bottom:.4vh;right:auto;margin-right:2.4vh}',
        '.xsl-cut{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}',
        '.xsl-name{flex:1 1 0;min-width:0}',
        '.xsl-count{flex:none;margin-left:1.4vh;font-size:2vh;opacity:.55}',
        '.xsl-sel{background:rgba(255,255,255,.13)}',
        '.xsl-active .xsl-sel{background:#00a4dc}',
        '.xsl-active .xsl-sel .xsl-count,.xsl-active .xsl-sel .xsl-info,.xsl-active .xsl-sel .xsl-no{opacity:.95}',
        '.xsl-logo{flex:none;width:9.6vh;height:6vh;margin-right:1.8vh;display:flex;align-items:center;',
        'justify-content:center;border-radius:.6vh;background:rgba(255,255,255,.09);overflow:hidden}',
        '.xsl-logo img{max-width:88%;max-height:86%;display:block}',
        '.xsl-no{font-size:2.1vh;opacity:.6}',
        '.xsl-text{flex:1 1 0;min-width:0}',
        '.xsl-line{display:flex;align-items:baseline}',
        '.xsl-line .xsl-no{flex:none;margin-right:1.2vh}',
        '.xsl-info{font-size:2vh;opacity:.65;margin-top:.2vh}',
        '.xsl-bar{height:.35vh;margin-top:.6vh;border-radius:.2vh;background:rgba(255,255,255,.2);overflow:hidden}',
        '.xsl-bar div{height:100%;background:#00a4dc}',
        '.xsl-active .xsl-sel .xsl-bar div{background:#fff}',
        '.xsl-now{flex:none;margin-left:1.4vh;font-size:1.8vh;font-weight:600;color:#4cc9f5}',
        '.xsl-active .xsl-sel .xsl-now{color:#fff}',
        '.xsl-here .xsl-name{color:#4cc9f5;font-weight:600}',
        '.xsl-active .xsl-sel.xsl-here .xsl-name{color:#fff}',
        '.xsl-foot{flex:none;height:6.5vh;padding:0 3vh;display:flex;align-items:center;font-size:1.9vh;opacity:.6}',
        '.xsl-empty{position:absolute;top:0;left:0;right:0;padding:3vh;opacity:.7}',
        '.xsl-poster{flex:none;width:8.4vh;height:12.4vh;margin-right:2vh;border-radius:.6vh;overflow:hidden;',
        'display:flex;align-items:center;justify-content:center;background:rgba(255,255,255,.09);font-size:3vh}',
        '.xsl-thumb{flex:none;width:16vh;height:9vh;margin-right:2vh;border-radius:.6vh;overflow:hidden;',
        'display:flex;align-items:center;justify-content:center;background:rgba(255,255,255,.09);font-size:3vh}',
        '.xsl-poster img,.xsl-thumb img{width:100%;height:100%;object-fit:cover;display:block}',
        '.xsl-two{display:-webkit-box;-webkit-line-clamp:2;-webkit-box-orient:vertical;overflow:hidden}',
        '.xsl-up .xsl-name{opacity:.8}',
        '.xsl-cats .xsl-row .xsl-name{font-size:2.3vh;line-height:1.15}',
        '.xsl-edge{position:fixed;left:0;top:50%;z-index:2147483645;transform:translate(-100%,-50%);',
        'padding:2.4vh 2.2vh;border-radius:0 1.2vh 1.2vh 0;background:rgba(10,12,16,.9);color:#fff;',
        'font-size:2.5vh;font-weight:600;cursor:pointer;transition:transform .2s ease-out}',
        '.xsl-edge.xsl-edge-on{transform:translate(0,-50%)}',
        '.xsl-icon{flex:none;width:2.8vh;height:2.8vh;margin-right:1.4vh;display:flex}',
        '.xsl svg{display:block;width:100%;height:100%;fill:currentColor}',
        '.xsl svg .xsl-stroke{fill:none;stroke:currentColor;stroke-width:2;stroke-linecap:round;stroke-linejoin:round}',
        '.xsl-fav{flex:none;width:6vh;height:6vh;margin:0 -1vh 0 .6vh;padding:1.5vh;opacity:0}',
        '.xsl-sel .xsl-fav{opacity:.7}',
        '.xsl-fav.xsl-fav-on{opacity:1;color:#ff5a7a}',
        '.xsl-active .xsl-sel .xsl-fav-on{color:#fff}',
        '.xsl svg .xsl-heart{fill:none;stroke:currentColor;stroke-width:2}',
        '.xsl-fav-on svg .xsl-heart{fill:currentColor}',
        '.xsl-input{display:none;flex:1 1 0;min-width:0;height:6vh;margin:0;padding:0 2vh;border:0;border-radius:.9vh;',
        'background:rgba(255,255,255,.13);color:#fff;font:inherit;font-size:2.7vh;outline:none;',
        '-webkit-appearance:none;appearance:none;-webkit-user-select:text;user-select:text}',
        '.xsl-input:focus{background:rgba(255,255,255,.2);box-shadow:0 0 0 .35vh #00a4dc}',
        '.xsl-finding .xsl-input{display:block}',
        '.xsl-finding .xsl-title,.xsl-finding .xsl-clock{display:none}',
        '.xsl-scroll,.xsl-btn{display:none}'
    ].join('');

    // Bilgisayar: fareye ozel ekler. Olculer vh yerine --xsl-u biriminden (bkz. deskUnit).
    var DESK_CSS = [
        '.xsl,.xsl .xsl-panel *{cursor:default!important}',
        '.xsl .xsl-row,.xsl .xsl-row *,.xsl-edge{cursor:pointer!important}',
        '.xsl .xsl-panel .xsl-input{cursor:text!important}',
        '.xsl-fav:hover{opacity:1}',
        '.xsl-cats .xsl-row:not(.xsl-sel):hover{background:rgba(255,255,255,.07)}',
        '.xsl-view .xsl-row{right:2.4vh}',
        '.xsl-scroll{display:block;position:absolute;top:0;right:0;bottom:0;width:2vh;opacity:.45}',
        '.xsl-scroll:hover,.xsl-scroll.xsl-drag{opacity:.9}',
        '.xsl-scroll div{position:absolute;right:.5vh;width:.9vh;border-radius:.5vh;background:rgba(255,255,255,.6)}'
    ].join('');

    // Telefon ve tablet: parmakla kaydirma, kapatma dugmesi, centik payi; dar ekranda (.xsl-one) tek sutun.
    var TOUCH_CSS = [
        '.xsl,.xsl *{-webkit-tap-highlight-color:transparent;-webkit-touch-callout:none;touch-action:pan-y}',
        '.xsl-panel{background:rgb(15,17,22);padding-left:env(safe-area-inset-left)}',
        '.xsl-view{overflow-y:auto;-webkit-overflow-scrolling:touch;overscroll-behavior:contain;scrollbar-width:none}',
        '.xsl-view::-webkit-scrollbar{display:none}',
        '.xsl-track{transition:none}',
        '.xsl-head{height:8.5vh;padding:0 1vh 0 3vh;align-items:center}',
        '.xsl-title{font-size:2.9vh}',
        '.xsl-foot{display:none}',
        '.xsl-btn{display:flex;flex:none;align-items:center;justify-content:center;width:7vh;height:7vh;font-size:3.2vh}',
        '.xsl-back,.xsl-cats .xsl-btn{display:none}',
        '.xsl-fav{width:7vh;height:7vh;padding:1.9vh;opacity:.5}',
        '.xsl-one .xsl-panel{width:100%}',
        '.xsl-one .xsl-col{position:absolute;top:0;bottom:0;left:0;right:0;width:100%;visibility:hidden;',
        'padding-top:env(safe-area-inset-top);padding-left:env(safe-area-inset-left);padding-right:env(safe-area-inset-right)}',
        '.xsl-one.xsl-open .xsl-active{visibility:visible}',
        '.xsl-one .xsl-back{display:flex;margin-left:-2vh;font-size:5vh;padding-bottom:.8vh}',
        '.xsl-one .xsl-cats .xsl-btn{display:flex}',
        '.xsl-edge{padding:2vh 1.8vh 2vh calc(1.8vh + env(safe-area-inset-left))}'
    ].join('');

    function tvLayout() {
        return /Web0S|webOS|Tizen|SMART-TV|SmartTV/i.test(navigator.userAgent)
            || document.documentElement.classList.contains('layout-tv');
    }

    /** Telefon ya da tablet (iPad kendini masaustu Safari olarak tanitabilir); cok dar pencere de oyle sayilir. */
    function touchLayout() {
        return !tvLayout() && (oneColumn() || document.documentElement.classList.contains('layout-mobile')
            || /Mobi|Android|iPhone|iPad/i.test(navigator.userAgent)
            || (navigator.maxTouchPoints > 1 && /Macintosh/.test(navigator.userAgent)));
    }

    function listEnabled() {
        return cfg.list !== false;
    }

    /** Listenin olcu birimi: TV'de ekran yuksekliginin %1'i, yakindan bakilan ekranda daha kucuk. */
    function listUnit() {
        return tvLayout() ? window.innerHeight / 100
            : touchLayout() ? 6.8 : Math.max(6.4, Math.min(8.4, window.innerHeight * .0068));
    }

    /** Iki sutunun sigmadigi dar ekran (dik tutulan telefon): sutunlar tek tek gorunur. */
    function oneColumn() {
        return !tvLayout() && window.innerWidth < 600;
    }

    function el(cls, parent, text) {
        var d = document.createElement('div');
        d.className = cls;
        if (text !== undefined) {
            d.textContent = text;
        }
        if (parent) {
            parent.appendChild(d);
        }
        return d;
    }

    function addListCss() {
        var kind = tvLayout() ? 'tv' : touchLayout() ? 'touch' : 'desk';
        var st = document.getElementById('xslStyle');
        if (!st) {
            st = document.createElement('style');
            st.id = 'xslStyle';
            document.head.appendChild(st);
        }

        // Jellyfin'in gorunumu ayarlardan degisebilir; bicim her acilista ona uyar.
        if (st.getAttribute('data-kind') !== kind) {
            st.setAttribute('data-kind', kind);
            st.textContent = kind === 'tv' ? LIST_CSS
                : (LIST_CSS + (kind === 'touch' ? TOUCH_CSS : DESK_CSS)).replace(/(-?[\d.]+)vh/g, 'calc($1 * var(--xsl-u))');
        }
        if (kind !== 'tv') {
            document.documentElement.style.setProperty('--xsl-u', listUnit() + 'px');
        }
        if (list) {
            list.root.classList.toggle('xsl-one', oneColumn());
        }
    }

    function pad2(n) {
        return (n < 10 ? '0' : '') + n;
    }

    function clock(ms) {
        var d = new Date(ms);
        return pad2(d.getHours()) + ':' + pad2(d.getMinutes());
    }

    /**
     * Tek sutunluk liste. Binlerce satirda da TV yavaslamasin diye yalnizca gorunen satirlar
     * (ve birkac komsusu) sayfada durur. pins: ozel gruplarin kaymadan durdugu ust bolum (kategorilerde).
     */
    function makeColumn(view, pins) {
        var track = el('xsl-track', view);
        var rows = {};
        var pinned = [];
        var pin = 0;
        var empty = el('xsl-empty', view);
        var bar = el('xsl-scroll', view);
        var thumb = el('', bar);
        var c = { items: [], focus: 0, top: 0, rowVh: 10, fill: null };

        function rowHeight() {
            return Math.max(24, Math.round(listUnit() * c.rowVh));
        }

        function maxTop() {
            return Math.max(0, (c.items.length - pin) * rowHeight() - view.clientHeight);
        }

        function drawPins() {
            if (!pins) {
                return;
            }
            pin = 0;
            while (pin < c.items.length && c.items[pin].special) {
                pin++;
            }
            // Alcak ekranda (yatay telefon) kategorilere yer kalmaz: hepsi birlikte kayar.
            if (pin * rowHeight() > pins.parentNode.clientHeight * .52) {
                pin = 0;
            }
            pins.textContent = '';
            pins.style.display = pin ? '' : 'none';
            pinned = c.items.slice(0, pin).map(function (item) {
                var row = el('xsl-row', pins);
                row.style.height = (rowHeight() - Math.round(rowHeight() * .06)) + 'px';
                c.fill(row, item);
                return row;
            });
        }

        function paint(jump, fromScroll) {
            var h = rowHeight();
            c.top = Math.max(0, Math.min(maxTop(), c.top));
            var first = pin + Math.max(0, Math.floor(c.top / h) - 3);
            var last = Math.min(c.items.length - 1, pin + Math.ceil((c.top + view.clientHeight) / h) + 3);
            pinned.forEach(function (row, i) {
                row.classList.toggle('xsl-sel', i === c.focus);
            });
            Object.keys(rows).forEach(function (k) {
                if (k < first || k > last) {
                    track.removeChild(rows[k]);
                    delete rows[k];
                }
            });
            for (var i = first; i <= last; i++) {
                if (!rows[i]) {
                    rows[i] = el('xsl-row', track);
                    rows[i].style.top = ((i - pin) * h) + 'px';
                    rows[i].style.height = (h - Math.round(h * .06)) + 'px';
                    c.fill(rows[i], c.items[i]);
                }
                rows[i].classList.toggle('xsl-sel', i === c.focus);
            }
            track.classList.toggle('xsl-jump', !!jump);
            if (touchLayout()) {
                // Parmakla kaydirma tarayicinindir: iz tam boyda durur, yalnizca konum esitlenir.
                track.style.transform = '';
                track.style.height = ((c.items.length - pin) * h) + 'px';
                if (!fromScroll && Math.abs(view.scrollTop - c.top) > 1) {
                    view.scrollTop = c.top;
                }
                return;
            }

            track.style.transform = 'translateY(' + (-c.top) + 'px)';

            var size = thumbSize();
            thumb.style.height = size + 'px';
            thumb.style.top = (maxTop() ? c.top / maxTop() * (view.clientHeight - size) : 0) + 'px';
            bar.style.visibility = maxTop() ? '' : 'hidden';
        }

        view.addEventListener('scroll', function () {
            if (touchLayout() && Math.abs(view.scrollTop - c.top) > 1) {
                c.top = view.scrollTop;
                paint(true, true);
                touchList();
            }
        });

        function thumbSize() {
            var all = (c.items.length - pin) * rowHeight();
            return all ? Math.max(36, Math.min(view.clientHeight, view.clientHeight * view.clientHeight / all)) : 0;
        }

        // Kaydirma cubugu (yalnizca bilgisayarda gorunur): tutup surukleme ya da cubuga basma.
        bar.addEventListener('mousedown', function (e) {
            e.preventDefault();
            e.stopPropagation();
            var offset = thumb.contains(e.target) ? e.clientY - thumb.getBoundingClientRect().top : thumbSize() / 2;
            var drag = function (ev) {
                consume(ev);
                touchList();
                var room = view.clientHeight - thumbSize();
                c.top = room > 0 ? (ev.clientY - view.getBoundingClientRect().top - offset) / room * maxTop() : 0;
                paint(true);
            };
            var end = function (ev) {
                consume(ev);
                listDragging = false;
                // Birakinca gelen tiklama satir secmesin.
                listQuietUntil = Date.now() + 150;
                bar.classList.remove('xsl-drag');
                window.removeEventListener('mousemove', drag, true);
                window.removeEventListener('mouseup', end, true);
            };
            listDragging = true;
            bar.classList.add('xsl-drag');
            window.addEventListener('mousemove', drag, true);
            window.addEventListener('mouseup', end, true);
            drag(e);
        });

        c.set = function (items, focus, emptyText) {
            track.textContent = '';
            empty.textContent = items.length ? '' : emptyText || '';
            rows = {};
            c.items = items;
            c.focus = Math.max(0, Math.min(items.length - 1, focus || 0));
            drawPins();
            // Secili satir ortaya yakin dursun: ustundeki ve altindaki kanallar da gorunsun.
            c.top = (c.focus - pin) * rowHeight() - (view.clientHeight - rowHeight()) / 2;
            paint(true);
        };

        c.move = function (to) {
            var h = rowHeight();
            var far = Math.abs(to - c.focus) > 12;
            c.focus = to;
            if (to >= pin) {
                c.top = Math.min(c.top, Math.max(0, (to - pin - 1) * h));
                c.top = Math.max(c.top, (to - pin + 2) * h - view.clientHeight);
            }
            paint(far);
        };

        c.scroll = function (count) {
            c.top += count * rowHeight();
            paint(false);
        };

        /** Fare tekerlegi / dokunmatik yuzey: piksel piksel kayar. */
        c.scrollPx = function (px) {
            c.top += px;
            paint(Math.abs(px) < 40);
        };

        /** Pencere boyutu degisince satirlar yeni olcuyle cizilir. */
        c.redraw = function () {
            track.textContent = '';
            rows = {};
            drawPins();
            paint(true);
        };

        c.refill = function () {
            pinned.forEach(function (row, i) {
                row.textContent = '';
                c.fill(row, c.items[i]);
            });
            Object.keys(rows).forEach(function (k) {
                rows[k].textContent = '';
                rows[k].classList.remove('xsl-here');
                c.fill(rows[k], c.items[k]);
            });
        };

        /** Satirin kalbine mi basildi. Olay ogesine bakilmaz: satir basma sirasinda yeniden cizilmis olabilir. */
        c.onHeart = function (i, clientX) {
            var heart = rows[i] && rows[i].querySelector('.xsl-fav');
            return !!heart && clientX >= heart.getBoundingClientRect().left;
        };

        c.page = function () {
            return Math.max(1, Math.floor(view.clientHeight / rowHeight()) - 1);
        };

        c.at = function (clientY) {
            var y = clientY - view.getBoundingClientRect().top;
            if (y < 0 && pin) {
                var p = Math.floor((clientY - pinned[0].getBoundingClientRect().top) / rowHeight());
                return p >= 0 && p < pin ? p : -1;
            }
            var i = y < 0 || y >= view.clientHeight ? -1 : pin + Math.floor((y + c.top) / rowHeight());
            return i >= 0 && i < c.items.length ? i : -1;
        };

        return c;
    }

    /** Kanallari Xtream kategorilerine ayirir; numara araligi disinda kalanlar "Diger" altinda. */
    function buildGroups(all) {
        var groups = categories.map(function (c) {
            return { name: c.Name, key: 'c:' + c.Name, items: [], guideAt: 0 };
        });
        var rest = { name: groups.length ? 'Diğer' : 'Tüm kanallar', key: 'c:', items: [], guideAt: 0 };
        all.forEach(function (ch) {
            var i = categoryIndex(channelNumber(ch));
            (i >= 0 ? groups[i] : rest).items.push(ch);
        });
        groups.push(rest);
        return groups.filter(function (g) { return g.items.length; });
    }

    var ICONS = {
        find: '<path d="M15.5 14h-.79l-.28-.27A6.47 6.47 0 0 0 16 9.5 6.5 6.5 0 1 0 9.5 16c1.61 0 3.09-.59 4.23-1.57l.27.28v.79l5 4.99L20.49 19l-4.99-5zm-6 0a4.5 4.5 0 1 1 0-9 4.5 4.5 0 0 1 0 9z"/>',
        fav: '<path d="M12 20.5l-1.3-1.2C6 15.1 3 12.3 3 8.9A4.9 4.9 0 0 1 7.9 4c1.6 0 3.1.7 4.1 1.9A5.4 5.4 0 0 1 16.1 4 4.9 4.9 0 0 1 21 8.9c0 3.4-3 6.2-7.7 10.4z"/>',
        recent: '<circle class="xsl-stroke" cx="12" cy="12" r="8.5"/><path class="xsl-stroke" d="M12 7.5V12l3 2"/>',
        'new': '<path d="M12 2.5l2.4 7.1 7.1 2.4-7.1 2.4-2.4 7.1-2.4-7.1L2.5 12l7.1-2.4z"/>',
        favnew: '<path d="M10 20.5l-1.2-1.1C4.4 15.4 1.5 12.8 1.5 9.6A4.6 4.6 0 0 1 6.1 5c1.5 0 2.9.7 3.9 1.8A5.1 5.1 0 0 1 13.9 5c.6 0 1.1.1 1.6.3-.4.8-.6 1.7-.6 2.6 0 3 2.1 5.4 4.9 5.9-1.4 2-3.8 4.1-7.4 7.3z"/><path d="M20 3h1.8v3.2H25v1.8h-3.2v3.2H20V8h-3.2V6.2H20z" transform="translate(-1.6 0)"/>',
        newseries: '<path d="M4 6H2v14a2 2 0 0 0 2 2h14v-2H4zm16-4H8a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V4a2 2 0 0 0-2-2zm-1 9h-4v4h-2v-4H9V9h4V5h2v4h4z"/>'
    };

    function icon(parent, cls, name) {
        var d = el(cls, parent);
        d.innerHTML = '<svg viewBox="0 0 24 24" aria-hidden="true">' + ICONS[name] + '</svg>';
        return d;
    }

    /** Favori bilgisi kanalda Jellyfin'in UserData'sinda, film ve dizide WatchList yanitinda (Fav). */
    function isFavorite(v) {
        return !!(v.UserData ? v.UserData.IsFavorite : v.Fav);
    }

    function setFavorite(v, on) {
        if (v.UserData) {
            v.UserData.IsFavorite = on;
        } else {
            v.Fav = on;
        }
    }

    function fillHeart(row, v) {
        var on = isFavorite(v);
        var d = icon(row, 'xsl-fav' + (on ? ' xsl-fav-on' : ''), 'fav');
        d.firstChild.firstChild.setAttribute('class', 'xsl-heart');
        d.setAttribute('role', 'button');
        d.setAttribute('aria-label', on ? 'Favorilerden çıkar' : 'Favorilere ekle');
    }

    /** Favoriye ekler / cikarir (Jellyfin hesabina yazilir; butun cihazlarda gorunur). */
    function toggleFavorite(v) {
        if (!v || !MODES[list.mode].fav) {
            return;
        }

        var on = !isFavorite(v);
        var a = api();
        applyFavorite(v, on);
        showText((on ? 'Favorilere eklendi: ' : 'Favorilerden çıkarıldı: ') + (v.Name || ''));
        a.updateFavoriteStatus(a.getCurrentUserId(), v.Id, on).then(null, function () {
            applyFavorite(v, !on);
            showText('Favori kaydedilemedi');
        });
    }

    function applyFavorite(v, on) {
        setFavorite(v, on);
        list.cats.items.forEach(function (g) {
            // Ayni film baska bir grupta ayri bir kayittir.
            (g.items || []).forEach(function (x) {
                if (x.Id === v.Id) {
                    setFavorite(x, on);
                }
            });
            if (g.special !== 'fav') {
                return;
            }
            if (!g.items) {
                g.count = Math.max(0, g.count + (on ? 1 : -1));
            } else if (g !== list.group) {
                // Favoriler acikken cikarilan oge yerinde kalir: yanlislikla basildiysa geri alinabilsin.
                g.items = g.items.filter(function (x) { return x.Id !== v.Id; }).concat(on ? [v] : []);
                if (list.mode === 'live') {
                    g.items.sort(compareChannels);
                }
            }
        });
        list.cats.refill();
        list.chans.refill();
    }

    function markWatched(ch) {
        if (ch && ch.UserData) {
            ch.UserData.LastPlayedDate = new Date().toISOString();
        }
    }

    /** Arama metni: buyuk/kucuk harf, Turkce harf ve aksan farki olmadan. */
    function fold(text) {
        return String(text || '').replace(/[İIı]/g, 'i').toLowerCase().normalize('NFD').replace(/[\u0300-\u036f]/g, '');
    }

    function findChannels(all, text) {
        var words = fold(text).split(/\s+/).filter(Boolean);
        var joined = words.join(' ');
        var tight = words.join('');
        var found = [];
        all.forEach(function (ch, i) {
            var name = fold(ch.Name);
            var number = String(ch.ChannelNumber || '');
            var score = number === joined ? 0
                : name.indexOf(joined) === 0 ? 1
                    : /^\d+$/.test(joined) && number.indexOf(joined) === 0 ? 2
                        : words.every(function (w) { return name.indexOf(w) >= 0; }) || name.replace(/\s+/g, '').indexOf(tight) >= 0 ? 3 : -1;
            if (score >= 0) {
                found.push({ score: score, i: i, ch: ch });
            }
        });
        found.sort(function (x, y) { return x.score - y.score || x.i - y.i; });
        return found.slice(0, 100).map(function (f) { return f.ch; });
    }

    function findGroup(kind) {
        if (!listFind[kind]) {
            listFind[kind] = { name: 'Ara', special: 'find', key: 'find', kind: kind, text: '', items: [], guideAt: 0 };
        }
        return listFind[kind];
    }

    /** Yazilani arar: kanallar eldeki listeden, film ve dizi sunucudan (kutuphaneden). */
    function runFind(g) {
        var request = ++findRequest;
        var text = g.text.trim();
        var done = function (items, failed) {
            if (request !== findRequest) {
                return;
            }
            g.items = items;
            g.failed = failed === true;
            g.busy = false;
            g.guideAt = 0;
            if (listOpen && list.group === g) {
                showGroup(g);
                if (g.enter && listColumn === 'find') {
                    setColumn('chans');
                }
            }
            g.enter = false;
        };

        clearTimeout(findTimer);
        g.enter = false;
        g.busy = text.length >= (g.kind === 'live' ? 1 : 2);
        if (!g.busy) {
            done([]);
            return;
        }

        findTimer = setTimeout(function () {
            if (g.kind === 'live') {
                done(findChannels(channels || [], text));
                return;
            }
            getJson('XtreamStrm/WatchList/' + g.kind + '/find', { q: text }).then(function (r) {
                done(Array.isArray(r) ? r : []);
            }, function () {
                done([], true);
            });
        }, g.kind === 'live' ? 120 : 350);
    }

    function emptyText(g) {
        if (g.special === 'find') {
            return g.busy ? 'Aranıyor…' : g.failed ? 'Arama yapılamadı.' : g.text.trim() ? 'Sonuç yok.'
                : g.kind === 'live' ? 'Kanal adı ya da numarası yazın.' : g.kind === 'series' ? 'Dizi adı yazın.' : 'Film adı yazın.';
        }
        if (g.failed) {
            return 'Liste alınamadı.';
        }
        if (g.special !== 'fav') {
            return 'Liste boş.';
        }
        var what = list.mode === 'live' ? 'kanal' : list.mode === 'series' ? 'dizi' : 'film';
        return 'Henüz favori yok. Eklemek için bir ' + what + (tvLayout()
            ? ' seçiliyken OK tuşunu basılı tutun ya da Yeşil tuşa basın.' : (what === 'film' ? 'in' : what === 'dizi' ? 'nin' : 'ın') + ' yanındaki kalbe basın.');
    }

    function playingId() {
        var i = channels ? currentIndex(channels) : -1;
        return i >= 0 ? channels[i].Id : null;
    }

    function fillGroup(row, g) {
        if (g.special) {
            icon(row, 'xsl-icon', g.special);
        }
        el('xsl-name xsl-two', row, g.name);
        if (g.up) {
            row.classList.add('xsl-up');
            return;
        }
        if (g.special === 'find' || (!g.items && typeof g.count !== 'number')) {
            return;
        }

        el('xsl-count', row, String(!g.items ? g.count : g.special === 'fav' ? g.items.filter(isFavorite).length : g.items.length));
        if (!g.special && (g.here || (g.items && indexOfChannel(g.items, list.playing) >= 0))) {
            row.classList.add('xsl-here');
        }
    }

    function imageUrl(id, tag, height) {
        return api().getUrl('Items/' + id + '/Images/Primary', { maxHeight: height, quality: 90, tag: tag });
    }

    /** Afis: hizla gecilen satirlar icin istenmez, satir ekranda kalirsa yuklenir. */
    function lateImage(box, url, fallback) {
        if (!url) {
            box.textContent = fallback;
            return;
        }

        setTimeout(function () {
            if (!document.body.contains(box)) {
                return;
            }
            var img = document.createElement('img');
            img.alt = '';
            img.onerror = function () { box.textContent = fallback; };
            img.src = url;
            box.appendChild(img);
        }, 120);
    }

    function duration(ticks) {
        var min = Math.round((ticks || 0) / 600000000);
        return !min ? '' : min < 60 ? min + ' dk' : Math.floor(min / 60) + ' sa' + (min % 60 ? ' ' + (min % 60) + ' dk' : '');
    }

    function position(ticks) {
        var sec = Math.floor(ticks / 10000000);
        return Math.floor(sec / 3600) + ':' + pad2(Math.floor(sec / 60) % 60) + ':' + pad2(sec % 60);
    }

    /** Filmin/bolumun izlenme durumu: kaldigi yer, izlendi ya da izleniyor. */
    function fillWatched(row, text, v) {
        if (v.Id === list.playing) {
            row.classList.add('xsl-here');
            el('xsl-now', row, 'İzleniyor');
        } else if (v.Position > 0) {
            el('xsl-info xsl-cut', text, 'Kaldığın yer: ' + position(v.Position));
            if (v.Ticks > 0) {
                el('', el('xsl-bar', text)).style.width = Math.min(100, Math.round(v.Position * 100 / v.Ticks)) + '%';
            }
        } else if (v.Played) {
            el('xsl-now', row, '✓ İzlendi');
        }
    }

    function fillTitle(row, v) {
        lateImage(el('xsl-poster', row), v.Image && imageUrl(v.Id, v.Image, 260), (v.Name || '?').charAt(0));
        var text = el('xsl-text', row);
        el('xsl-name xsl-two', text, v.Name || '');
        el('xsl-info xsl-cut', text, [v.Year, duration(v.Ticks), v.Rating ? '★ ' + v.Rating.toFixed(1) : ''].filter(Boolean).join('  ·  '));
        fillWatched(row, text, v);
        fillHeart(row, v);
    }

    function fillEpisode(row, v) {
        lateImage(el('xsl-thumb', row), v.Image && imageUrl(v.Id, v.Image, 200), v.No ? String(v.No) : '?');
        var text = el('xsl-text', row);
        // Adi zaten "3. Bölüm" olan bolume numara bir daha yazilmaz.
        el('xsl-name xsl-cut', text, (v.No && parseInt(v.Name, 10) !== v.No ? v.No + '. ' : '') + (v.Name || v.No + '. Bölüm'));
        el('xsl-info xsl-cut', text, duration(v.Ticks));
        fillWatched(row, text, v);
    }

    function fillChannel(row, ch) {
        var number = ch.ChannelNumber || '';
        var logo = el('xsl-logo', row);
        var tag = ch.ImageTags && ch.ImageTags.Primary;
        if (tag) {
            var img = document.createElement('img');
            img.alt = '';
            img.onerror = function () {
                if (img.parentNode) {
                    img.parentNode.removeChild(img);
                }
            };
            img.src = imageUrl(ch.Id, tag, 120);
            logo.appendChild(img);
        }

        var text = el('xsl-text', row);
        var line = el('xsl-line', text);
        el('xsl-no', line, number);
        el('xsl-name xsl-cut', line, ch.Name || '');

        var now = Date.now();
        var p = guide[ch.Id];
        if (p && p.start <= now && p.end > now) {
            el('xsl-info xsl-cut', text, clock(p.start) + '–' + clock(p.end) + '  ' + p.name);
            var bar = el('', el('xsl-bar', text));
            bar.style.width = Math.round((now - p.start) * 100 / (p.end - p.start)) + '%';
        }

        if (ch.Id === list.playing) {
            row.classList.add('xsl-here');
            el('xsl-now', row, 'İzleniyor');
        }
        fillHeart(row, ch);
    }

    /** Gruptaki kanallarda su an oynayan programlar (Jellyfin'in rehberinden). */
    function loadGuide(g) {
        if (Date.now() - g.guideAt < GUIDE_CACHE_MS) {
            return;
        }

        g.guideAt = Date.now();
        for (var i = 0; i < g.items.length; i += 50) {
            getJson('LiveTv/Programs', {
                UserId: api().getCurrentUserId(),
                ChannelIds: g.items.slice(i, i + 50).map(function (c) { return c.Id; }).join(','),
                IsAiring: true,
                EnableImages: false,
                EnableUserData: false,
                EnableTotalRecordCount: false
            }).then(function (r) {
                ((r && r.Items) || []).forEach(function (p) {
                    guide[p.ChannelId] = { name: p.Name || '', start: Date.parse(p.StartDate), end: Date.parse(p.EndDate) };
                });
                if (listOpen && list.group === g) {
                    list.chans.refill();
                }
            }, function () {
                g.guideAt = 0;
            });
        }
    }

    /** Listenin turleri: baslik, satir bicimi, secim ve alttaki yardim yazisi. */
    var MODES = {
        live: {
            title: 'Kategoriler', edge: 'Kanallar ›', rowVh: 10, fill: fillChannel, pick: pickChannel,
            shown: loadGuide, fav: true, ok: 'OK: aç', left: 'Sol: kategoriler', show: 'OK: kanalları göster'
        },
        movies: {
            title: 'Film kategorileri', edge: 'Filmler ›', rowVh: 15, fill: fillTitle, pick: pickVideo,
            fav: true, ok: 'OK: aç', left: 'Sol: kategoriler', show: 'OK: filmleri göster'
        },
        series: {
            title: 'Dizi kategorileri', edge: 'Diziler ›', rowVh: 15, fill: fillTitle, pick: pickSeries,
            fav: true, ok: 'OK: bölümler', left: 'Sol: kategoriler', show: 'OK: dizileri göster'
        },
        episodes: {
            title: 'Sezonlar', edge: 'Bölümler ›', rowVh: 11.5, fill: fillEpisode, pick: pickVideo,
            ok: 'OK: bölümü aç', left: 'Sol: sezonlar', show: 'OK: bölümleri göster'
        }
    };

    /** Izlenene gore liste turu; bilinmiyorsa (or. tanitim filmi) null. */
    function playingKind() {
        if (session.isLive) {
            return 'live';
        }
        var type = session.item && session.item.Type;
        return type === 'Movie' ? 'movies' : type === 'Episode' && session.item.SeriesId ? 'episodes' : null;
    }

    function showGroup(g) {
        var find = !!g && g.special === 'find';
        list.group = g;
        list.head.classList.toggle('xsl-finding', find);
        if (find && list.input.value !== g.text) {
            list.input.value = g.text;
        }
        if (find) {
            list.input.placeholder = g.kind === 'live' ? 'Kanal ara' : g.kind === 'series' ? 'Dizi ara' : 'Film ara';
        }
        list.chanTitle.textContent = !g || g.up ? '' : g.name;
        clearTimeout(listGuideTimer);
        if (!g || g.up) {
            list.chans.set([], 0, g ? 'OK: bütün dizi kategorileri' : 'Liste boş.');
            return;
        }

        if (!g.items) {
            list.chans.set([], 0, 'Yükleniyor…');
            loadGroup(g).then(function () {
                if (listOpen && list.group === g) {
                    showGroup(g);
                }
            });
            return;
        }

        list.chans.set(g.items, indexOfChannel(g.items, list.target || list.playing), emptyText(g));
        var shown = MODES[list.mode].shown;
        if (shown) {
            // Kategoriler arasinda hizla gezerken her biri icin rehber sorulmasin.
            listGuideTimer = setTimeout(function () { shown(g); }, 250);
        }
    }

    /** Film/dizi kategorisinin ogelerini kutuphaneden alir (bir kez). */
    function loadGroup(g) {
        if (!g.loading) {
            g.loading = getJson('XtreamStrm/WatchList/' + g.kind + '/' + g.key).then(function (r) {
                g.items = Array.isArray(r) ? r : [];
                if (g.special && listOpen) {
                    list.cats.refill();
                }
            }, function () {
                g.items = [];
                g.failed = true;
            });
        }
        return g.loading;
    }

    /** Vurgulanan (dar ekranda gorunen) sutun. */
    function markColumn(name) {
        list.catsEl.classList.toggle('xsl-active', name === 'cats');
        list.chansEl.classList.toggle('xsl-active', name === 'chans');
    }

    /** Kategoriden iceri girer: aramada yazi alanina, digerlerinde ogelere. */
    function enterGroup() {
        var g = list.cats.items[list.cats.focus];
        setColumn(g && g.special === 'find' ? 'find' : 'chans');
    }

    function leaveInput() {
        if (document.activeElement === list.input) {
            list.input.blur();
        }
    }

    function setColumn(name) {
        if (name === 'find') {
            var f = list.cats.items[list.cats.focus];
            clearTimeout(listFillTimer);
            if (list.group !== f) {
                showGroup(f);
            }
            listColumn = 'find';
            markColumn(oneColumn() ? 'chans' : '');
            list.input.focus();
            list.foot.textContent = tvLayout() ? 'Aşağı: sonuçlar  ·  Geri: kategoriler' : 'Enter ya da aşağı ok: sonuçlar  ·  Esc: kapat';
            touchList();
            return;
        }

        // Secimi bekleyen kategori varsa ogelerine gecmeden once yuklensin.
        if (name === 'chans') {
            var g = list.cats.items[list.cats.focus];
            clearTimeout(listFillTimer);
            if (g && g.up) {
                openSeries(g.seriesId);
                return;
            }
            if (list.group !== g) {
                showGroup(g);
            }
            if (!list.chans.items.length) {
                // Kategori yukleniyorsa gelince gecilir (kullanici o arada baska kategoriye gecmediyse).
                if (g && g.loading && !g.items) {
                    if (oneColumn()) {
                        markColumn('chans');
                    }
                    g.loading.then(function () {
                        if (listOpen && list.group === g && listColumn === 'cats' && g.items.length
                            && (!oneColumn() || list.chansEl.classList.contains('xsl-active'))) {
                            showGroup(g);
                            setColumn('chans');
                        }
                    });
                }
                return;
            }
        }

        var mode = MODES[list.mode];
        listColumn = name;
        markColumn(name);
        leaveInput();
        if (!tvLayout()) {
            list.foot.textContent = 'Tıklayınca açılır  ·  Oklar ve Enter da çalışır  ·  Esc: '
                + (list.mode === 'episodes' && list.fromSeries ? 'diziler' : 'kapat');
            return;
        }
        list.foot.textContent = (name === 'cats' ? mode.show : mode.ok + (mode.fav && okUpSeen ? '  ·  OK basılı: favori' : mode.fav ? '  ·  Yeşil: favori' : '') + '  ·  ' + mode.left)
            + '  ·  Geri: ' + (list.mode === 'episodes' && list.fromSeries ? 'diziler' : 'kapat');
    }

    function focusCategory(i) {
        list.cats.move(i);
        clearTimeout(listFillTimer);
        listFillTimer = setTimeout(function () { showGroup(list.cats.items[i]); }, list.mode === 'live' ? 80 : 250);
    }

    /** Secimin yapildigi grup; aramadan secilen icin liste sonra kendi kategorisinde acilir. */
    function rememberGroup(kind, key, id) {
        listLast[kind] = key === 'find' ? null : { key: key, id: id };
    }

    function pickChannel(ch) {
        rememberGroup('live', list.group.key, ch.Id);
        closeList();
        show(ch);
        if (ch.Id !== list.playing) {
            playChannel(ch);
        }
    }

    /** Film ya da bolumu acar; yarim kalmissa kaldigi yerden surer. */
    function pickVideo(v) {
        var name = list.mode === 'episodes' ? list.seriesName + ' · ' + list.group.name + ' · ' + (v.No ? v.No + '. bölüm' : v.Name) : v.Name;
        if (list.group.key) {
            rememberGroup(list.group.kind, list.group.key, v.Id);
        } else if (list.fromSeries) {
            rememberGroup('series', list.fromSeries, list.seriesId);
        }
        closeList();
        showText(name);
        if (v.Id === list.playing) {
            return;
        }

        (session.id ? Promise.resolve(session) : refreshSession()).then(function (s) {
            var a = api();
            var query = { playCommand: 'PlayNow', itemIds: v.Id };
            if (v.Position > 0) {
                query.startPositionTicks = v.Position;
            }
            return a.ajax({ type: 'POST', url: a.getUrl('Sessions/' + s.id + '/Playing', query) });
        }).then(function () {
            setTimeout(refreshSession, 5000);
        }, function () {
            showText('Açılamadı: ' + name);
        });
    }

    function pickSeries(v) {
        openEpisodes(v.Id, v.Name, list.group.key);
    }

    function pickItem(i) {
        var item = list.chans.items[i];
        if (item) {
            MODES[list.mode].pick(item);
        }
    }

    function touchList() {
        clearTimeout(listIdleTimer);
        listIdleTimer = setTimeout(closeList, listColumn === 'find' ? FIND_IDLE : LIST_IDLE);
    }

    function dropOkHold() {
        clearTimeout(okTimer);
        okTimer = null;
    }

    /** Kumandada OK: kisa basis (birakinca) acar, basili tutunca favoriye ekler / cikarir. */
    function pressOk(i) {
        var item = list.chans.items[i];
        if (!okUpSeen || !MODES[list.mode].fav || !item) {
            pickItem(i);
            return;
        }

        okItem = item;
        clearTimeout(okTimer);
        okTimer = setTimeout(function () {
            okTimer = null;
            if (listOpen) {
                toggleFavorite(item);
            }
        }, OK_HOLD);
    }

    function buildList() {
        var root = el('xsl');
        root.setAttribute('role', 'dialog');
        root.setAttribute('aria-label', 'Yayın listesi');
        var panel = el('xsl-panel', root);

        var catsEl = el('xsl-col xsl-cats', panel);
        var catHead = el('xsl-head', catsEl);
        var catTitle = el('xsl-title xsl-two', catHead);
        el('xsl-btn xsl-close', catHead, '✕');
        var pins = el('xsl-pins', catsEl);
        var catsView = el('xsl-view', catsEl);

        var chansEl = el('xsl-col xsl-chans', panel);
        var head = el('xsl-head', chansEl);
        var back = el('xsl-btn xsl-back', head, '‹');
        var chanTitle = el('xsl-title xsl-cut', head);
        var input = document.createElement('input');
        input.className = 'xsl-input';
        input.type = 'text';
        input.setAttribute('aria-label', 'Ara');
        input.setAttribute('autocomplete', 'off');
        input.setAttribute('autocorrect', 'off');
        input.setAttribute('autocapitalize', 'off');
        input.setAttribute('enterkeyhint', 'search');
        input.spellcheck = false;
        head.appendChild(input);
        var clockEl = el('xsl-clock', head);
        el('xsl-btn xsl-close', head, '✕');
        var chansView = el('xsl-view', chansEl);
        var foot = el('xsl-foot', chansEl);

        list = {
            root: root, catsEl: catsEl, chansEl: chansEl, catTitle: catTitle, chanTitle: chanTitle, clock: clockEl, foot: foot,
            head: head, input: input,
            cats: makeColumn(catsView, pins),
            chans: makeColumn(chansView),
            mode: 'live', group: null, playing: null, target: null, seriesName: '', fromSeries: null
        };
        list.cats.rowVh = 7;
        list.cats.fill = fillGroup;

        // Isaretci (LG sihirli kumanda) olaylari Jellyfin'e gecmesin: tiklama yayini duraklatiyor.
        ['click', 'dblclick', 'mousedown', 'mouseup', 'pointerdown', 'pointerup', 'mousemove', 'pointermove', 'contextmenu'].forEach(function (t) {
            root.addEventListener(t, function (e) { e.stopPropagation(); });
        });
        ['touchstart', 'touchmove', 'touchend'].forEach(function (t) {
            root.addEventListener(t, function (e) { e.stopPropagation(); }, { passive: true });
        });

        input.addEventListener('input', function () {
            touchList();
            var g = list.group;
            if (g && g.special === 'find' && g.text !== input.value) {
                g.text = input.value;
                runFind(g);
            }
        });
        // Alana isaretciyle basilinca da yazma durumuna gecilir.
        input.addEventListener('focus', function () {
            if (listOpen && listColumn !== 'find' && list.group && list.group.special === 'find') {
                setColumn('find');
            }
        });

        root.addEventListener('mousemove', touchList);
        root.addEventListener('click', function (e) {
            touchList();
            var before = listRequest;
            if (!panel.contains(e.target) || e.target.classList.contains('xsl-close')) {
                closeList();
            } else if (e.target === back) {
                setColumn('cats');
            } else if (catsView.contains(e.target) || pins.contains(e.target)) {
                var g = list.cats.at(e.clientY);
                if (g >= 0) {
                    list.cats.move(g);
                    enterGroup();
                }
            } else if (chansView.contains(e.target)) {
                var i = list.chans.at(e.clientY);
                if (i >= 0 && list.chans.onHeart(i, e.clientX)) {
                    toggleFavorite(list.chans.items[i]);
                } else if (i >= 0) {
                    pickItem(i);
                }
            }
            if (listRequest !== before) {
                listQuietUntil = Date.now() + 400;
            }
        });

        // Kategori isaretci uzerinden gecince degismez (kanallara giderken baska kategoriye kaymasin).
        chansView.addEventListener('mousemove', function (e) {
            if (listDragging || (e.clientX === listPointer.x && e.clientY === listPointer.y)) {
                return;
            }
            listPointer = { x: e.clientX, y: e.clientY };
            touchList();
            var i = list.chans.at(e.clientY);
            if (i >= 0 && (i !== list.chans.focus || listColumn === 'cats')) {
                // Arama yazilirken fare oynarsa yazi alani birakilmaz.
                if (listColumn !== 'find') {
                    setColumn('chans');
                }
                list.chans.focus = i;
                list.chans.scroll(0);
            }
        });

        root.addEventListener('wheel', function (e) {
            e.preventDefault();
            e.stopPropagation();
            touchList();
            var col = catsEl.contains(e.target) ? list.cats : list.chans;
            if (tvLayout() || e.deltaMode) {
                col.scroll(e.deltaY > 0 ? 2 : -2);
            } else {
                col.scrollPx(e.deltaY);
            }
        }, { passive: false });
    }

    function openList() {
        var kind = playingKind();
        if (listOpen || !kind) {
            return;
        }

        if (!list) {
            buildList();
        }
        addListCss();
        if (!document.body.contains(list.root)) {
            document.body.appendChild(list.root);
        }

        listOpen = true;
        listReturnFocus = document.activeElement;
        pushBack();
        hideEdge();
        touchList();
        list.clock.textContent = clock(Date.now());
        // Tarayici kapali durumu bir kez cizsin ki acilis kayarak gelsin.
        void list.root.offsetWidth;
        list.root.classList.add('xsl-open');

        if (kind === 'live') {
            openLive();
            return;
        }

        // Bolum kendiliginden ilerlemis olabilir: izlenen oge acarken yeniden sorulur.
        var item = session.item;
        var request = startMode(kind);
        refreshSession().then(function () {
            if (!listOpen || request !== listRequest) {
                return;
            }

            if (playingKind() && !session.isLive) {
                item = session.item;
            }
            if (item.Type === 'Movie') {
                openCatalog('movies', item.Id);
            } else {
                openEpisodes(item.SeriesId, item.SeriesName, null);
            }
        });
    }

    /** Listenin turunu degistirir; sonuc gelene kadar sutunlar bos durur. */
    function startMode(mode, leftTitle) {
        clearTimeout(listFillTimer);
        clearTimeout(listGuideTimer);
        list.mode = mode;
        list.group = null;
        list.target = null;
        list.fromSeries = null;
        list.catTitle.textContent = leftTitle || MODES[mode].title;
        list.chanTitle.textContent = '';
        list.chans.rowVh = MODES[mode].rowVh;
        list.chans.fill = MODES[mode].fill;
        list.cats.set([], 0);
        list.chans.set([], 0, 'Yükleniyor…');
        setColumn('cats');
        if (oneColumn()) {
            markColumn('chans');
        }
        return ++listRequest;
    }

    /** Gruplari gosterir ve secili grubu acar (istek bu arada eskidiyse dokunmaz). */
    function fillMode(request, groups, current, emptyText) {
        if (!listOpen || request !== listRequest) {
            return false;
        }

        list.cats.set(groups, current, emptyText);
        showGroup(groups[current]);
        if (oneColumn() && groups.length && groups[current].special !== 'find') {
            // Tek sutunda once izlenenin bulundugu liste; kategorilere ‹ ile donulur.
            setColumn(groups[current].up ? 'cats' : 'chans');
        }
        return true;
    }

    function failMode(request, text) {
        if (listOpen && request === listRequest) {
            closeList();
            showText(text);
        }
    }

    /** Kanal listesinin basindaki ozel gruplar; favori ve izlenme bilgisi Jellyfin'den. */
    function liveSpecials(all) {
        var find = findGroup('live');
        if (find.text.trim()) {
            find.items = findChannels(all, find.text);
        }
        var recent = all.filter(function (c) { return c.UserData && c.UserData.LastPlayedDate; });
        recent.sort(function (x, y) { return Date.parse(y.UserData.LastPlayedDate) - Date.parse(x.UserData.LastPlayedDate); });
        var groups = [find, { name: 'Favoriler', special: 'fav', key: 'fav', items: all.filter(isFavorite), guideAt: 0 }];
        if (recent.length) {
            groups.push({ name: 'Son izlenenler', special: 'recent', key: 'recent', items: recent.slice(0, RECENT_COUNT), guideAt: 0 });
        }
        return groups;
    }

    /**
     * Acilista secili grup: izlenen oge listeden secildiyse secildigi grup; kanallarda favori varsa
     * Favoriler; yoksa izlenenin bulundugu kategori.
     */
    function startGroup(groups, kind, id) {
        var last = listLast[kind];
        var here = -1;
        var first = -1;
        var fav = -1;
        for (var i = 0; i < groups.length; i++) {
            var g = groups[i];
            var has = g.here || (!!g.items && indexOfChannel(g.items, id) >= 0);
            if (last && last.key === g.key && (last.id === id || (has && !g.special)) && (g.special !== 'find' || has)) {
                return i;
            }
            if (g.special) {
                fav = kind === 'live' && g.special === 'fav' && g.items.length ? i : fav;
            } else {
                first = first < 0 ? i : first;
                here = here < 0 && has ? i : here;
            }
        }
        return fav >= 0 ? fav : here >= 0 ? here : Math.max(0, first);
    }

    function openLive() {
        var request = startMode('live');
        loadChannels().then(function (all) {
            return categoriesLoading.then(function () { return all; });
        }).then(function (all) {
            if (list.source !== all || list.sourceCats !== categories) {
                listGroups = buildGroups(all);
                list.source = all;
                list.sourceCats = categories;
            }
            list.playing = playingId();
            markWatched(all[indexOfChannel(all, list.playing)]);
            var groups = liveSpecials(all).concat(listGroups);
            var current = startGroup(groups, 'live', list.playing);
            if (fillMode(request, groups, current, 'Kanal yok.') && groups[current].special) {
                // Favoriler ya da son izlenenlerle acildiysa tek tusla kanala gecilir.
                setColumn('chans');
            }
        }).then(null, function () {
            failMode(request, 'Kanal listesi alınamadı');
        });
    }

    /** Xtream film ya da dizi kategorileri; target: secili gelecek film/dizi; enter: ogelere gecilir. */
    function openCatalog(kind, target, enter) {
        var request = startMode(kind);
        list.target = target;
        list.playing = session.item && (kind === 'series' ? session.item.SeriesId : session.item.Id);
        getJson('XtreamStrm/WatchList/' + kind, target ? { playing: target } : {}).then(function (r) {
            var groups = (Array.isArray(r) ? r : []).map(function (c) {
                var special = /^(fav|favnew|recent|new|newseries)$/.test(c.key) ? c.key : null;
                return { name: c.name, key: c.key, kind: kind, count: c.count, special: special, here: c.here, items: special && c.count === 0 ? [] : null };
            });
            if (groups.length) {
                groups.unshift(findGroup(kind));
            }
            var current = startGroup(groups, kind, target);
            groups.forEach(function (g) { g.here = g.here && target === list.playing; });
            if (fillMode(request, groups, current, 'Kategori yok.') && enter && groups.length) {
                setColumn('chans');
            }
        }).then(null, function () {
            failMode(request, 'Liste alınamadı');
        });
    }

    function openSeries(seriesId, enter) {
        openCatalog('series', seriesId, enter);
    }

    /** Dizinin sezonlari ve bolumleri; fromSeries: dizi listesinden gelindiyse kategorisi. */
    function openEpisodes(seriesId, name, fromSeries) {
        var request = startMode('episodes', name);
        list.playing = session.item && session.item.Id;
        list.seriesId = seriesId;
        list.seriesName = name || '';
        list.fromSeries = fromSeries;
        getJson('Shows/' + seriesId + '/Episodes', {
            UserId: api().getCurrentUserId(),
            IsMissing: false,
            EnableImages: true,
            EnableImageTypes: 'Primary',
            ImageTypeLimit: 1,
            EnableUserData: true
        }).then(function (r) {
            var groups = [{ name: '‹  Tüm diziler', up: true, seriesId: seriesId }];
            var bySeason = {};
            var current = -1;
            var next = -1;
            ((r && r.Items) || []).forEach(function (e) {
                var no = e.ParentIndexNumber;
                var key = no === undefined || no === null ? 'x' : String(no);
                if (bySeason[key] === undefined) {
                    bySeason[key] = groups.length;
                    groups.push({ name: key === '0' ? 'Özel bölümler' : key === 'x' ? 'Bölümler' : key + '. Sezon', items: [] });
                }
                var data = e.UserData || {};
                groups[bySeason[key]].items.push({
                    Id: e.Id, Name: e.Name, No: e.IndexNumber, Ticks: e.RunTimeTicks,
                    Image: e.ImageTags && e.ImageTags.Primary,
                    Position: data.PlaybackPositionTicks || 0, Played: !!data.Played
                });
                if (e.Id === list.playing) {
                    current = bySeason[key];
                } else if (next < 0 && no !== 0 && !data.Played) {
                    // Baska bir dizi: izlenmemis ilk bolum secili gelsin.
                    next = bySeason[key];
                    list.target = e.Id;
                }
            });
            if (current >= 0) {
                list.target = null;
            }
            current = current >= 0 ? current : Math.max(next, 0) || Math.min(1, groups.length - 1);
            if (fillMode(request, groups, current) && !groups[current].up) {
                // Sezonu secmeye gerek kalmasin: dogrudan bolumlere gecilir.
                setColumn('chans');
            }
        }).then(null, function () {
            failMode(request, 'Bölümler alınamadı');
        });
    }

    /*
     * Telefonda Geri (Android tusu, iOS kenar kaydirmasi) liste acikken sayfadan cikip yayini
     * kapatmasin: acarken gecmise ayni adresle bir adim eklenir, Geri onu geri alir.
     */
    var backOurs = 0;

    function pushBack() {
        if (!touchLayout() || (history.state && history.state.xslList)) {
            return;
        }
        try {
            var state = { xslList: true };
            Object.keys(history.state || {}).forEach(function (k) { state[k] = history.state[k]; });
            history.pushState(state, '');
        } catch (e) {
            // Gecmis kullanilamazsa Geri eskisi gibi davranir.
        }
    }

    function popBack() {
        if (history.state && history.state.xslList) {
            backOurs++;
            history.back();
        }
    }

    function onPopState(e) {
        if (backOurs > 0) {
            backOurs--;
            e.stopImmediatePropagation();
        } else if (listOpen && touchLayout() && onVideoPage()) {
            e.stopImmediatePropagation();
            closeList();
        }
    }

    function closeList() {
        clearTimeout(listIdleTimer);
        clearTimeout(listFillTimer);
        clearTimeout(listGuideTimer);
        if (listOpen) {
            listOpen = false;
            listRequest++;
            dropOkHold();
            if (document.activeElement === list.input) {
                list.input.blur();
                if (listReturnFocus && listReturnFocus !== document.body && document.body.contains(listReturnFocus)) {
                    listReturnFocus.focus();
                }
            }
            popBack();
            list.root.classList.remove('xsl-open');
        }
    }

    function listKeyName(e) {
        switch (e.keyCode) {
            case 13: return 'ok';
            case 37: return 'left';
            case 39: return 'right';
            case 405: return 'yellow';
            // S: bilgisayarda listeyi acar / kapatir (Jellyfin'in kullanmadigi tus)
            case 83: return tvLayout() || /^(INPUT|TEXTAREA)$/.test((e.target && e.target.tagName) || '') ? null : 'yellow';
            case 35: return 'end';
            case 36: return 'home';
            // Geri: LG webOS 461, Tizen 10009, klavye Esc / Geri silme
            case 461:
            case 10009:
            case 27:
            case 8: return 'back';
            default: return keyName(e);
        }
    }

    /** Liste acikken tuslar; true = tus kullanildi (Jellyfin'e gecmez). */
    function listKey(k, repeat) {
        var inCats = listColumn === 'cats';
        var col = inCats ? list.cats : list.chans;
        var n = col.items.length;
        var go = inCats ? focusCategory : col.move;
        var finding = !inCats && list.group && list.group.special === 'find';
        touchList();
        if (k !== 'ok') {
            dropOkHold();
        }

        if (k === 'back' && list.mode === 'episodes' && list.fromSeries) {
            listLast.series = { key: list.fromSeries, id: list.seriesId };
            openSeries(list.seriesId, true);
        } else if (k === 'back' || k === 'yellow') {
            closeList();
        } else if (k.charAt(0) === 'd' && k.length === 2) {
            // Rakam canli yayinda kanal numarasidir; film ve dizide bir ise yaramaz.
            if (list.mode === 'live') {
                closeList();
                if (cfg.remote !== false) {
                    handle(k);
                }
            }
        } else if (!n) {
            return true;
        } else if (k === 'up' && finding && col.focus === 0) {
            // Sonuclarin basindan yukari: yazi alani.
            if (!repeat) {
                setColumn('find');
            }
        } else if (k === 'green') {
            if (!inCats && !repeat) {
                toggleFavorite(col.items[col.focus]);
            }
        } else if (k === 'up' || k === 'down') {
            var to = col.focus + (k === 'down' ? 1 : -1);
            // Basa / sona sarma yalnizca yeni basista; tus basili tutulunca ucta durur.
            if (to < 0 || to >= n) {
                to = repeat ? col.focus : (to + n) % n;
            }
            go(to);
        } else if (k === 'chup' || k === 'chdown') {
            go(Math.max(0, Math.min(n - 1, col.focus + (k === 'chdown' ? 1 : -1) * col.page())));
        } else if (k === 'home' || k === 'end') {
            go(k === 'home' ? 0 : n - 1);
        } else if (k === 'red' || k === 'blue') {
            var cats = list.cats.items.length;
            list.cats.move((list.cats.focus + (k === 'blue' ? 1 : -1) + cats) % cats);
            showGroup(list.cats.items[list.cats.focus]);
        } else if (k === 'left') {
            if (!inCats) {
                setColumn('cats');
            } else if (list.mode === 'episodes' && !repeat) {
                openSeries(list.seriesId);
            }
        } else if (k === 'right') {
            if (inCats) {
                enterGroup();
            }
        } else if (k === 'ok') {
            if (inCats) {
                enterGroup();
            } else if (!repeat) {
                pressOk(col.focus);
            }
        }
        return true;
    }

    /** Yazi alanindayken listeye ait tuslar; false = tus yaziya kalir. */
    function inputKey(e) {
        switch (e.keyCode) {
            case 13:
            case 40:
                if (list.chans.items.length && !list.group.busy) {
                    setColumn('chans');
                } else {
                    // Sonuc gelince gecilir.
                    list.group.enter = list.group.busy;
                }
                return true;
            case 38:
                return true;
            case 37:
                if (list.input.selectionStart || list.input.selectionEnd || oneColumn()) {
                    return false;
                }
                setColumn('cats');
                return true;
            case 27:
            case 461:
            case 10009:
                if (tvLayout() || oneColumn()) {
                    setColumn('cats');
                } else {
                    closeList();
                }
                return true;
            case 405:
                closeList();
                return true;
            default:
                return false;
        }
    }

    function consumeKey(e) {
        swallowKeyUp[e.keyCode] = true;
        consume(e);
    }

    /** Listenin tuslari; true = tus kullanildi. */
    function onListKey(e) {
        if (listOpen && e.target === list.input) {
            touchList();
            if (inputKey(e)) {
                consumeKey(e);
            } else {
                // Harf yaziya gider; Jellyfin'in kisayollari (bosluk, F, M...) calismaz.
                e.stopImmediatePropagation();
            }
            return true;
        }

        if (!listEnabled() || e.ctrlKey || e.altKey || e.metaKey || e.shiftKey) {
            return false;
        }

        var k = listKeyName(e);
        if (!k) {
            return false;
        }

        if (listOpen) {
            consumeKey(e);
            listKey(k, e.repeat);
            return true;
        }

        if ((k !== 'left' && k !== 'up' && k !== 'yellow') || !api() || !onVideoPage() || dialogOpen()) {
            return false;
        }

        // Canli yayinda Sol, film ve dizide Yukari acar. Oklar alt cubuk acikken cubuktaki
        // dugmeler arasinda gezinir.
        // Bilgisayarda Yukari ok ses, o yuzden filmde yalnizca S acar; cubukta okla gezinme de yoktur.
        var kind = playingKind();
        var desk = !tvLayout();
        if (!kind || (k !== 'yellow' && (k !== (kind === 'live' ? 'left' : desk ? '' : 'up') || (!desk && osdVisible())))) {
            return false;
        }

        consumeKey(e);
        if (!e.repeat) {
            openList();
        }
        return true;
    }

    function onKeyUp(e) {
        if (e.keyCode === 13) {
            okUpSeen = true;
            if (okTimer) {
                dropOkHold();
                if (listOpen) {
                    pickItem(list.chans.items.indexOf(okItem));
                }
            }
        }
        if (swallowKeyUp[e.keyCode]) {
            delete swallowKeyUp[e.keyCode];
            consume(e);
        } else if (listOpen && e.target === list.input) {
            e.stopImmediatePropagation();
        }
    }

    function hideEdge() {
        clearTimeout(listEdgeTimer);
        if (listEdge) {
            listEdge.classList.remove('xsl-edge-on');
        }
    }

    /** Isaretci oynayinca (telefonda ekrana dokununca) sol kenarda listeyi acan dugme belirir. */
    function onPointer(e) {
        if (listOpen || !playingKind() || !listEnabled() || !onVideoPage() || dialogOpen()) {
            return;
        }

        if (e.type === 'mousemove') {
            if (e.clientX === listPointer.x && e.clientY === listPointer.y) {
                return;
            }
            listPointer = { x: e.clientX, y: e.clientY };
        }

        addListCss();
        if (!listEdge) {
            listEdge = el('xsl-edge');
            ['mousedown', 'mouseup', 'pointerdown', 'pointerup', 'dblclick'].forEach(function (t) {
                listEdge.addEventListener(t, function (ev) { ev.stopPropagation(); });
            });
            listEdge.addEventListener('click', function (ev) {
                consume(ev);
                listQuietUntil = Date.now() + 400;
                openList();
            });
        }
        listEdge.textContent = MODES[playingKind()].edge;
        if (!document.body.contains(listEdge)) {
            document.body.appendChild(listEdge);
            void listEdge.offsetWidth;
        }
        listEdge.classList.add('xsl-edge-on');
        clearTimeout(listEdgeTimer);
        listEdgeTimer = setTimeout(hideEdge, 3500);
    }

    function onQuietClick(e) {
        if (Date.now() < listQuietUntil) {
            consume(e);
        }
    }

    function onResize() {
        if (listOpen) {
            addListCss();
            list.cats.redraw();
            list.chans.redraw();
        }
    }

    function onKey(e) {
        if (onListKey(e)) {
            return;
        }

        if (cfg.remote === false || e.ctrlKey || e.altKey || e.metaKey || e.shiftKey) {
            return;
        }

        var k = keyName(e);
        if (!k || !api() || !onVideoPage() || dialogOpen()) {
            return;
        }

        var isArrow = k === 'up' || k === 'down';
        if (isArrow && (!cfg.arrows || osdVisible())) {
            return;
        }

        // Donulecek kanal yokken Yesil tus Jellyfin'e kalir.
        if (k === 'green' && !previousId) {
            return;
        }

        // Kategori bilgisi yoksa Kirmizi / Mavi Jellyfin'e kalir.
        if ((k === 'red' || k === 'blue') && !categories.length) {
            return;
        }

        if (session.isLive && Date.now() - session.at < 60000) {
            consume(e);
            handle(k);
            return;
        }

        // Durum bilinmiyor: kanal tuslari baska bir ise yaramadigi icin sorup devam et.
        if (k === 'chup' || k === 'chdown') {
            consume(e);
            refreshSession().then(function (s) {
                if (s.isLive) {
                    handle(k);
                }
            });
        }
    }

    /**
     * Xtream Filmler / Diziler kutusundan bir film, dizi, sezon ya da bolum sayfasi acildiysa
     * kutuphanedeki karsiliginin kartina gecer (afis, ozet, izlenme durumu kutuphanedeki gibi).
     */
    var redirecting = {};

    function openLibraryCard() {
        var m = /[#/](details|list)\?(.*)$/.exec(location.hash || '');
        if (!m || !api() || cfg.libraryCard === false) {
            return;
        }

        var params = {};
        m[2].split('&').forEach(function (kv) {
            var i = kv.indexOf('=');
            if (i > 0) {
                params[kv.slice(0, i)] = decodeURIComponent(kv.slice(i + 1));
            }
        });

        var id = m[1] === 'details' ? params.id : params.parentId;
        if (!id || redirecting[id]) {
            return;
        }

        redirecting[id] = true;
        var a = api();
        loadFolderChannelId().then(function () {
            return getJson('Users/' + a.getCurrentUserId() + '/Items/' + id);
        }).then(function (item) {
            if (!item || !catalogChannelIds[item.ChannelId]) {
                return null;
            }

            return getJson('XtreamStrm/LibraryItem/' + id);
        }).then(function (r) {
            var target = r && r.id;
            // Kullanici bu arada baska sayfaya gectiyse yonlendirme yapilmaz.
            if (target && location.hash.indexOf(id) !== -1) {
                var serverId = params.serverId || (a.serverId && a.serverId()) || '';
                location.replace('#/details?id=' + target + (serverId ? '&serverId=' + serverId : ''));
            }
        }).then(function () {
            delete redirecting[id];
        }, function () {
            delete redirecting[id];
        });
    }

    /*
     * Kutudaki kart hic gorunmesin diye tiklama sayfa acilmadan yakalanir: Xtream Filmler /
     * Diziler listesindeyken bir karta tiklaninca kutuphanedeki karsiligi sorulur, varsa
     * dogrudan onun karti acilir; yoksa (kategori klasoru gibi) tiklama normal devam eder.
     */
    var interceptParent = null;
    var libraryCache = {};

    function hashParam(name) {
        var m = new RegExp('[?&]' + name + '=([^&]+)').exec(location.hash || '');
        return m ? decodeURIComponent(m[1]) : null;
    }

    function updateIntercept() {
        interceptParent = null;
        var parentId = /[#/]list\?/.test(location.hash || '') ? hashParam('parentId') : null;
        if (!parentId || !api() || cfg.libraryCard === false) {
            return;
        }

        var a = api();
        loadFolderChannelId().then(function () {
            // Kutunun kok sayfasinda yalnizca kategori klasorleri var (kutuphane karsiligi yok).
            if (catalogChannelIds[parentId]) {
                return null;
            }

            return getJson('Users/' + a.getCurrentUserId() + '/Items/' + parentId);
        }).then(function (item) {
            if (item && catalogChannelIds[item.ChannelId] && hashParam('parentId') === parentId) {
                interceptParent = parentId;
            }
        }, function () { });
    }

    function lookupLibrary(id) {
        if (Object.prototype.hasOwnProperty.call(libraryCache, id)) {
            return Promise.resolve(libraryCache[id]);
        }

        return getJson('XtreamStrm/LibraryItem/' + id).then(function (r) {
            libraryCache[id] = (r && r.id) || null;
            return libraryCache[id];
        }, function () {
            return null;
        });
    }

    function onCardClick(e) {
        if (!interceptParent || hashParam('parentId') !== interceptParent || !e.target || !e.target.closest) {
            return;
        }

        var card = e.target.closest('[data-id]');
        if (!card || card.getAttribute('data-xtream-skip')) {
            return;
        }

        // Kart uzerindeki oynat / menu dugmeleri kendi isini yapsin.
        var action = e.target.closest('[data-action]');
        if (action && action !== card && action.getAttribute('data-action') !== 'link') {
            return;
        }

        var id = card.getAttribute('data-id');
        var origin = e.target;
        consume(e);
        lookupLibrary(id).then(function (target) {
            if (target) {
                var a = api();
                var serverId = card.getAttribute('data-serverid') || (a.serverId && a.serverId()) || '';
                location.hash = '#/details?id=' + target + (serverId ? '&serverId=' + serverId : '');
            } else {
                // Karsiligi yok: tiklama, tiklanan ogenin kendisine geri verilir (resim, ad, dugme).
                card.setAttribute('data-xtream-skip', '1');
                try {
                    origin.click();
                } finally {
                    card.removeAttribute('data-xtream-skip');
                }
            }
        });
    }

    window.addEventListener('click', onCardClick, true);

    function onRoute(wasVideo) {
        if (!onVideoPage()) {
            closeList();
            hideEdge();
        }

        openLibraryCard();
        updateIntercept();

        routeTimers.forEach(clearTimeout);
        routeTimers = [];

        // Kanal degisirken oynatici sayfasi yeniden acilabilir; o durumda bilgi korunur.
        if (!wasVideo || !onVideoPage()) {
            session.isLive = false;
            session.itemId = null;
            session.item = null;
            pending = -1;
            digits = '';
        }

        if (onVideoPage()) {
            // Oynatma bilgisi sunucuya birkac saniye icinde ulasir.
            [1500, 4000, 9000].forEach(function (ms) {
                routeTimers.push(setTimeout(refreshSession, ms));
            });
            loadChannels().then(null, function () { });
        }
    }

    function tick() {
        if (location.href !== lastHref) {
            var wasVideo = lastVideo;
            lastHref = location.href;
            lastVideo = onVideoPage();
            onRoute(wasVideo);
        } else if (onVideoPage() && api() && Date.now() - session.at > SESSION_MAX_AGE) {
            refreshSession();
        }
    }

    window.addEventListener('keydown', onKey, true);
    window.addEventListener('keyup', onKeyUp, true);
    window.addEventListener('mousemove', onPointer, true);
    window.addEventListener('touchstart', onPointer, { capture: true, passive: true });
    window.addEventListener('resize', onResize);
    window.addEventListener('popstate', onPopState, true);
    ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'click', 'dblclick'].forEach(function (t) {
        window.addEventListener(t, onQuietClick, true);
    });
    setInterval(tick, 1000);
})();
