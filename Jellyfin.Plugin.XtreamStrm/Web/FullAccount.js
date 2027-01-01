/*
 * Xtream STRM - izleme siniri doluyken soru (AskWhenFull) ve yedege gecis mesaji.
 *
 * Yanitta "XtreamNote" varsa (yedek hesaba ya da yedek kanala gecildi, kanal acilmadi) mesaj oynaticinin
 * ustunde birkac saniye gosterilir. Sunucunun mesaj komutu LG TV uygulamasinda hic gorunmuyor.
 *
 * Oynatma bilgisi istegine "xtreamAsk=1" eklenir. Xtream hesaplarinin hepsi doluysa sunucu Jellyfin'e ve
 * saglayiciya hic gitmeden "dolu" der (XtreamBusy). Burada hangi hesaptan acilacagi sorulur:
 *   "<hesap> hesabindan ac"  o hesapta Jellyfin'de izleyen cihaz durdurulur, hesap bosalinca bu o hesaptan
 *                            acilir (xtreamAccount); hesabi Jellyfin disinda biri kullaniyorsa saglayici karar verir
 *   "Vazgec"                 hicbir sey acilmaz, hata penceresi de cikmaz
 * Kumanda: ok tuslari secer, OK onaylar, Geri vazgecer. ES5 (eski TV tarayicisi).
 */
(function () {
    'use strict';

    if (window.__xtreamFullAsk || typeof window.fetch !== 'function' || typeof Promise === 'undefined') {
        return;
    }
    window.__xtreamFullAsk = true;

    var target = /\/Items\/[0-9a-fA-F-]{32,36}\/PlaybackInfo(\?|$)/i;
    var origFetch = window.fetch;

    function addParam(url, p) {
        return url + (url.indexOf('?') < 0 ? '?' : '&') + p;
    }

    /**
     * Sunucuya "sorabilirim" isaretiyle sorar; hesaplar doluysa soruyu gosterir, secime gore durdurup yeniden
     * sorar ya da "yine de ac" der. doFetch(url) -> Promise<Response>. Sonuc oynaticiya verilecek yanittir.
     */
    function isJson(resp) {
        return resp && resp.status === 200 && (resp.headers.get('Content-Type') || '').indexOf('json') >= 0;
    }

    // Son yanittaki mesaj gosterilir; yanit aynen doner.
    function withNote(resp) {
        if (!isJson(resp)) {
            return resp;
        }

        return resp.clone().json().then(function (data) {
            if (data && data.XtreamNote && !data.XtreamBusy) {
                note(String(data.XtreamNote));
            }
            return resp;
        }, function () {
            return resp;
        });
    }

    function flow(url, doFetch) {
        var asked = addParam(url, 'xtreamAsk=1');

        function run(u) {
            return doFetch(u).then(function (resp) {
                if (!isJson(resp)) {
                    return resp;
                }

                return resp.clone().json().then(function (data) {
                    if (!data || !data.XtreamBusy) {
                        if (data && data.XtreamNote) {
                            note(String(data.XtreamNote));
                        }
                        return resp;
                    }

                    return ask(data.XtreamBusy).then(function (choice) {
                        if (choice.type === 'cancel') {
                            return CANCEL;
                        }

                        if (choice.type === 'force') {
                            return doFetch(addParam(u, 'xtreamForce=1')).then(withNote);
                        }

                        // Secilen hesaptaki izleyiciler durdurulur, sonra icerik o hesaptan istenir.
                        return stopAll(choice.stop, choice.key).then(function () {
                            if (choice.close) {
                                choice.close();
                            }
                            return doFetch(addParam(u, 'xtreamForce=1&xtreamAccount=' + encodeURIComponent(choice.key))).then(withNote);
                        });
                    });
                }, function () {
                    return resp;
                });
            });
        }

        return run(asked);
    }

    // Vazgec: Jellyfin'e yanit verilmez. Hata yaniti verilirse oynatici ust uste iki hata penceresi
    // gosterir ("hiz siniri" ve "bir hata olustu"); kullanici zaten vazgecti. Bekleme simgesi kapatilir.
    var CANCEL = {};

    function quiet() {
        var spinners = document.querySelectorAll('.docspinner');
        for (var k = 0; k < spinners.length; k++) {
            spinners[k].classList.remove('mdlSpinnerActive');
        }
        return new Promise(function () { });
    }

    function wanted(url) {
        return typeof url === 'string' && target.test(url) && url.indexOf('xtreamAsk=') < 0 && url.indexOf('xtreamForce=') < 0;
    }

    window.fetch = function (input, init) {
        if (!wanted(input)) {
            return origFetch.apply(this, arguments);
        }

        var self = this;
        return flow(input, function (u) {
            return origFetch.call(self, u, init);
        }).then(function (resp) {
            return resp === CANCEL ? quiet() : resp;
        });
    };

    // Jellyfin web (10.11+) oynatma bilgisini XMLHttpRequest ile ister: istek burada fetch ile yapilir,
    // yanit (soru bittikten sonra) XMLHttpRequest nesnesine yazilip olaylari tetiklenir.
    var XHR = window.XMLHttpRequest && window.XMLHttpRequest.prototype;
    if (XHR && typeof Object.defineProperty === 'function') {
        var origOpen = XHR.open;
        var origSend = XHR.send;
        var origHeader = XHR.setRequestHeader;

        XHR.open = function (method, url) {
            this.__xs = wanted(url) ? { method: method, url: url, headers: {} } : null;
            return origOpen.apply(this, arguments);
        };

        XHR.setRequestHeader = function (name, value) {
            if (this.__xs) {
                this.__xs.headers[name] = value;
            }
            return origHeader.apply(this, arguments);
        };

        XHR.send = function (body) {
            var xs = this.__xs;
            if (!xs) {
                return origSend.apply(this, arguments);
            }

            var xhr = this;
            var init = { method: xs.method, headers: xs.headers, credentials: xhr.withCredentials ? 'include' : 'same-origin' };
            if (body !== undefined && body !== null && xs.method !== 'GET' && xs.method !== 'HEAD') {
                init.body = body;
            }

            flow(xs.url, function (u) {
                return origFetch.call(window, u, init);
            }).then(function (resp) {
                if (resp === CANCEL) {
                    quiet();
                    return;
                }
                return resp.text().then(function (text) {
                    deliver(xhr, resp, text);
                });
            }, function () {
                // Ag hatasi: istek eskisi gibi gonderilir.
                xhr.__xs = null;
                origSend.call(xhr, body);
            });
        };
    }

    function deliver(xhr, resp, text) {
        var headers = '';
        var map = {};
        resp.headers.forEach(function (v, k) {
            headers += k + ': ' + v + '\r\n';
            map[k.toLowerCase()] = v;
        });
        var response = text;
        if (xhr.responseType === 'json') {
            try {
                response = JSON.parse(text);
            } catch (e) {
                response = null;
            }
        }

        function set(name, value) {
            Object.defineProperty(xhr, name, { configurable: true, get: function () { return value; } });
        }

        set('readyState', 4);
        set('status', resp.status);
        set('statusText', resp.statusText || (resp.status === 200 ? 'OK' : ''));
        set('responseText', text);
        set('response', response);
        set('responseURL', resp.url || '');
        xhr.getAllResponseHeaders = function () {
            return headers;
        };
        xhr.getResponseHeader = function (name) {
            var v = map[String(name).toLowerCase()];
            return v === undefined ? null : v;
        };

        ['readystatechange', 'load', 'loadend'].forEach(function (name) {
            var ev;
            try {
                ev = name === 'readystatechange' ? new Event(name) : new ProgressEvent(name);
            } catch (e) {
                ev = document.createEvent('Event');
                ev.initEvent(name, false, false);
            }
            xhr.dispatchEvent(ev);
        });
    }

    var noteBox = null;
    var noteTimer = null;

    /** Oynaticinin ustunde, ust ortada 8 sn kalan bilgi (tiklamayi ve tuslari engellemez). */
    function note(text) {
        if (!document.body) {
            return;
        }

        if (!noteBox) {
            noteBox = document.createElement('div');
            noteBox.setAttribute('style', 'position:fixed;top:6%;left:0;right:0;z-index:100002;text-align:center;pointer-events:none;');
            var inner = document.createElement('div');
            inner.setAttribute('style', 'display:inline-block;max-width:80%;background:rgba(0,0,0,.82);color:#fff;padding:.7em 1.2em;'
                + 'border-radius:.5em;font-size:1.25em;line-height:1.4;box-shadow:0 0 1.5em rgba(0,0,0,.5);');
            noteBox.appendChild(inner);
        }

        noteBox.firstChild.textContent = text;
        if (!noteBox.parentNode) {
            document.body.appendChild(noteBox);
        }

        if (noteTimer) {
            clearTimeout(noteTimer);
        }
        noteTimer = setTimeout(function () {
            if (noteBox && noteBox.parentNode) {
                noteBox.parentNode.removeChild(noteBox);
            }
            noteTimer = null;
        }, 8000);
    }

    function stop(sessionId, account) {
        var a = window.ApiClient;
        if (!a) {
            return Promise.resolve();
        }

        return Promise.resolve(a.ajax({
            type: 'POST',
            url: a.getUrl('XtreamStrm/Busy/Stop', { sessionId: sessionId, account: account }),
            dataType: 'json'
        })).then(function () { }, function () { });
    }

    // Sirayla durdurur (her biri hesapta yer acilmasini en fazla ~15 sn bekler).
    function stopAll(ids, account) {
        var p = Promise.resolve();
        (ids || []).forEach(function (id) {
            p = p.then(function () {
                return stop(id, account);
            });
        });
        return p;
    }

    var open = false;

    function ask(busy) {
        if (open) {
            return Promise.resolve({ type: 'cancel' });
        }

        return new Promise(function (resolve) {
            open = true;
            var accounts = busy.Accounts || [];
            var i;

            var overlay = document.createElement('div');
            overlay.setAttribute('style', 'position:fixed;top:0;left:0;right:0;bottom:0;z-index:100000;background:rgba(0,0,0,.75);'
                + 'display:flex;align-items:center;justify-content:center;font-family:inherit;');
            var box = document.createElement('div');
            box.setAttribute('style', 'background:#1f1f1f;color:#fff;max-width:36em;width:90%;padding:1.6em;border-radius:.6em;'
                + 'box-shadow:0 0 2em rgba(0,0,0,.6);font-size:1.15em;line-height:1.45;');
            var title = document.createElement('div');
            title.setAttribute('style', 'font-size:1.3em;font-weight:bold;margin-bottom:.6em;');
            title.textContent = 'İzleme sınırı dolu';
            var text = document.createElement('div');
            text.setAttribute('style', 'white-space:pre-line;margin-bottom:1em;opacity:.9;');
            text.textContent = String(busy.Text || '').replace(/^İzleme sınırı dolu[.:]?\s*/, '');
            box.appendChild(title);
            box.appendChild(text);

            var buttons = [];
            function addButton(label, choice, detail) {
                var b = document.createElement('button');
                b.type = 'button';
                b.textContent = label;
                b.setAttribute('style', 'display:block;width:100%;margin-top:.5em;padding:.8em 1em;font-size:1em;text-align:left;'
                    + 'border:0;border-radius:.4em;background:#333;color:#fff;cursor:pointer;outline:none;');
                if (detail) {
                    var d = document.createElement('div');
                    d.setAttribute('style', 'font-size:.85em;opacity:.8;margin-top:.25em;white-space:pre-line;');
                    d.textContent = detail;
                    b.appendChild(d);
                }
                b.addEventListener('click', function () {
                    done(choice);
                });
                b.addEventListener('focus', function () {
                    b.style.background = '#00a4dc';
                });
                b.addEventListener('blur', function () {
                    b.style.background = '#333';
                });
                b.addEventListener('mouseenter', function () {
                    b.focus();
                });
                box.appendChild(b);
                buttons.push(b);
            }

            // Her dolu hesap bir secenek; altinda o hesapta neyin kapanacagi yazar.
            for (i = 0; i < accounts.length; i++) {
                var acc = accounts[i];
                var lines = [];
                var stopIds = [];
                var vs = acc.Viewers || [];
                for (var j = 0; j < vs.length; j++) {
                    if (vs[j].CanStop) {
                        stopIds.push(vs[j].SessionId);
                        lines.push('Durdurulur: ' + vs[j].Label);
                    } else {
                        lines.push('Kesilebilir: ' + vs[j].Label);
                    }
                }
                if (acc.External) {
                    lines.push(vs.length ? 'Jellyfin dışında da bir izleme var; o da kesilebilir.'
                        : 'Jellyfin dışında bir cihazda kullanılıyor; o izleme kesilebilir.');
                }
                // "GUEK hesabindan ac (1/1 dolu)"; ad zaten "... hesap" ise "Ana hesaptan ac".
                addButton((/hesap$/i.test(acc.Label) ? acc.Label + 'tan aç' : acc.Label + ' hesabından aç') + ' (' + acc.State + ')',
                    { type: 'account', key: acc.Key, stop: stopIds }, lines.join('\n'));
            }
            if (!accounts.length) {
                addButton('Yine de aç (öbür izleme kesilebilir)', { type: 'force' });
            }
            addButton('Vazgeç', { type: 'cancel' });

            overlay.appendChild(box);
            document.body.appendChild(overlay);
            // Jellyfin'in yukleniyor halkasi pencerenin ustunde kalip metni kapatiyor; pencere acikken gizlenir.
            var spinners = document.querySelectorAll('.docspinner');
            for (i = 0; i < spinners.length; i++) {
                spinners[i].style.visibility = 'hidden';
            }
            var focused = 0;
            buttons[0].focus();

            function move(d) {
                focused = (focused + d + buttons.length) % buttons.length;
                buttons[focused].focus();
            }

            function onKey(e) {
                var handled = true;
                switch (e.keyCode) {
                    case 38:
                    case 37:
                        move(-1);
                        break;
                    case 40:
                    case 39:
                        move(1);
                        break;
                    case 13:
                        buttons[focused].click();
                        break;
                    case 461:
                    case 10009:
                    case 27:
                    case 8:
                        done({ type: 'cancel' });
                        break;
                    default:
                        handled = false;
                }
                if (handled) {
                    e.preventDefault();
                    e.stopPropagation();
                    if (e.stopImmediatePropagation) {
                        e.stopImmediatePropagation();
                    }
                }
            }

            function done(choice) {
                window.removeEventListener('keydown', onKey, true);
                if (choice.type === 'account' && choice.stop.length) {
                    // Hesap bosalana kadar (en fazla ~15 sn) bilgi gosterilir.
                    while (buttons.length) {
                        box.removeChild(buttons.pop());
                    }
                    text.textContent = 'Durduruluyor, hesap boşalınca açılacak…';
                    choice.close = close;
                    resolve(choice);
                    return;
                }
                close();
                resolve(choice);
            }

            function close() {
                if (overlay.parentNode) {
                    overlay.parentNode.removeChild(overlay);
                }
                for (var k = 0; k < spinners.length; k++) {
                    spinners[k].style.visibility = '';
                }
                open = false;
            }

            window.addEventListener('keydown', onKey, true);
        });
    }
})();
