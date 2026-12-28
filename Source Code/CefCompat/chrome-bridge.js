// CEF 扩展 chrome.* 兼容桥。每个扩展拥有独立实例，content_scripts 通过闭包绑定各自的 chrome，
// 避免多个扩展在同一页面共享 window.chrome.runtime.id 造成串号。
(function () {
  if (window.__cgBridgeFactory) return;
  window.__cgExtBridges = window.__cgExtBridges || {};
  window.__cgExtReceivers = window.__cgExtReceivers || {};

  // 内置用户脚本中 Bilibili / YouTube SponsorBlock 共用 window.SBLogs 全局名，
  // 后加载者会用只有 debug/warn 的对象覆盖 lifecycle/lifecycleSummary，
  // 导致 pageReady/ready、pageReady/state 生命周期日志抛出 TypeError。
  // 统一补齐必需字段，保持两个用户脚本的日志结构兼容。
  (function () {
    if (typeof window === 'undefined') return;
    var state = window.SBLogs;
    if (!state || typeof state !== 'object') state = { debug: [], warn: [], lifecycle: [], lifecycleSummary: {} };
    try {
      Object.defineProperty(window, 'SBLogs', {
        configurable: true, enumerable: true,
        get: function () { return state; },
        set: function (v) {
          if (!v || typeof v !== 'object') return;
          if (!Array.isArray(v.debug)) v.debug = [];
          if (!Array.isArray(v.warn)) v.warn = [];
          if (!Array.isArray(v.lifecycle)) v.lifecycle = [];
          if (!v.lifecycleSummary || typeof v.lifecycleSummary !== 'object') v.lifecycleSummary = {};
          state = v;
        }
      });
    } catch (e) {}
  })();

  window.__cgBridgeFactory = function (__id, __mode, __mv, __manifestJson, __virtualOrigin) {
    if (window.__cgExtBridges[__id]) return window.__cgExtBridges[__id];
    var __manifest;
    try { __manifest = JSON.parse(__manifestJson); } catch (e) { __manifest = {}; }
    var __seq = 0, __portSeq = 0, __pending = {}, __ports = {};
    var __sender = Math.random().toString(36).slice(2) + '_' + Date.now().toString(36);
    var __bridgeCreatedAt = Date.now();
    var __msgListeners = [], __installListeners = [], __alarmListeners = [], __webRequestListeners = [];
    var __contextMenuListeners = [], __actionListeners = [], __notificationListeners = [];
    var __portListeners = [], __storageListeners = [], __dnrListeners = [], __webNavListeners = [];
    var __historyVisitedListeners = [], __historyDeletedListeners = [], __cookiesChangedListeners = [];
    var __selfTab = { id: 0, index: 0, url: location.href, title: document.title || '', active: true, pinned: false };

    // 同源桥地址：HTTP/HTTPS 页面直接走当前源的 /__cg_msg，扩展虚拟源保留 /__cg_ext 前缀；
    // chrome-error://、about:blank、chrome-extension:// 等特殊页面统一走 CEF 拦截的 HTTPS 虚拟源，
    // 避免 HTTP 桥地址在安全上下文中被 Mixed Content 拦截（万象星核核心报错的常见根因）。
    // Chromium 会直接拦截无原生扩展注册的 chrome-extension:// 子资源（ERR_BLOCKED_BY_CLIENT），
    // 因此扩展页面与 chrome.runtime.getURL 统一使用 CEF 的虚拟 HTTPS 源。
    var __extOrigin = (__virtualOrigin || 'https://cg-ext.local/__cg_ext') + '/' + __id;
    var __bridgeBase = location.protocol === 'http:' || location.protocol === 'https:'
      ? (location.pathname.indexOf('/__cg_ext/') === 0 ? location.origin + '/__cg_ext' : location.origin)
      : __extOrigin;
    var __bridgeUrl = __bridgeBase + '/__cg_msg?extId=' + encodeURIComponent(__id) + '&ctx=' + encodeURIComponent(__sender) + '&mode=' + encodeURIComponent(__mode);

    var __outQueue = [];
    var __outTimer = 0;
    function __deliverList(list) {
      if (!list || !list.length) return;
      list.forEach(function (item) {
        try {
          var m = (typeof item === 'string') ? JSON.parse(item) : item;
          var fn = m && window.__cgExtReceivers && window.__cgExtReceivers[m.extId];
          if (fn) fn(item); else window.__cgReceive(item);
        } catch (e) {}
      });
    }
    // 唯一主通道：同源 __cg_msg POST。请求体携带 JS→C# 消息，响应体直接携带 C#→JS 回包，
    // 同一次请求/响应完成一次往返，不依赖跨 JS World 的 postMessage 或独立轮询竞态。
    function __sendBatch(batch) {
      try {
        var payload = batch && batch.length ? batch.join('\n') : '';
        fetch(__bridgeUrl, { method: 'POST', body: payload, credentials: 'omit' })
          .then(function (r) { return r.ok ? r.json() : []; })
          .then(__deliverList)
          .catch(function () {});
      } catch (e) {}
    }
    function __flushOut() {
      __outTimer = 0;
      var batch = __outQueue.splice(0);
      if (batch.length) __sendBatch(batch);
    }
    function __post(o) {
      try {
        o.extId = __id;
        o.mode = __mode;
        o.sender = __sender;
        o.ctx = __sender;
        __outQueue.push(JSON.stringify(o));
        if (!__outTimer) __outTimer = setTimeout(__flushOut, 0);
        return true;
      } catch (e) {}
      return false;
    }
    function __request(o, cb, fallback) {
      var id = 'r' + (++__seq) + '_' + Math.random().toString(36).slice(2);
      o.seq = id;
      return new Promise(function (resolve) {
        __pending[id] = function (m) {
          var v = m && m.data !== undefined ? m.data : (m && m.result !== undefined ? m.result : fallback);
          // 统一回传 reply 消息对象，与所有 API 的 cb(m => m.data) / .then(m => m.data) 约定一致。
          var wrapped = { t: 'ext-reply', seq: id, data: v };
          if (cb) cb(wrapped);
          resolve(wrapped);
        };
        if (!__post(o)) setTimeout(function () {
          var f = __pending[id];
          if (f) { delete __pending[id]; f({}); }
        }, 0);
      });
    }
    function __tabInfo(t) {
      if (t && typeof t === 'object') return t;
      return { id: 0, index: 0, url: location.href, title: document.title || '', active: true, pinned: false };
    }
    var __deferredExtMsgs = [];
    function __flushDeferredExtMsgs() {
      if (!__msgListeners.length || !__deferredExtMsgs.length) return;
      var pending = __deferredExtMsgs.splice(0);
      pending.forEach(function (entry) {
        clearTimeout(entry.timer);
        __deliverList([entry.raw]);
      });
    }
    function __addListener(arr, fn) {
      if (typeof fn === 'function' && arr.indexOf(fn) < 0) {
        arr.push(fn);
        if (arr === __msgListeners) __flushDeferredExtMsgs();
      }
    }
    function __removeListener(arr, fn) { var i = arr.indexOf(fn); if (i >= 0) arr.splice(i, 1); }
    function __hasListener(arr, fn) { return arr.indexOf(fn) >= 0; }
    function __fire(arr, args) {
      arr.slice().forEach(function (fn) { try { fn.apply(null, args); } catch (e) {} });
    }
    function __event(arr, extra) {
      return Object.assign({
        addListener: function (f) { __addListener(arr, f); },
        removeListener: function (f) { __removeListener(arr, f); },
        hasListener: function (f) { return __hasListener(arr, f); }
      }, extra || {});
    }

    window.__cgExtReceivers[__id] = function (raw) {
      var m;
      try { m = (typeof raw === 'string') ? JSON.parse(raw) : raw; } catch (e) { return; }
      if (!m || m.extId !== __id) return;
      if (m.sender && m.sender === __sender && m.t !== 'ext-reply' && m.t !== 'ext-msg-reply') return;
      if (m.seq && __pending[m.seq]) {
        var pcb = __pending[m.seq];
        delete __pending[m.seq];
        pcb(m);
        return;
      }
      switch (m.t) {
        case 'ext-msg': {
          var responded = false, asyncListener = false;
          var sender = { id: m.fromExtId || __id, tab: __tabInfo(m.tab), url: m.frameUrl || '' };
          var payload = m.msg;
          if (typeof payload === 'string') { try { payload = JSON.parse(payload); } catch (e) {} }
          __msgListeners.slice().forEach(function (fn) {
            try {
              var ret = fn(payload, sender, function (r) {
                if (!responded) {
                  responded = true;
                  __post({ t: 'ext-msg-reply', to: m.fromSeq, data: r });
                }
              });
              // 传统异步监听器返回 true，表示稍后通过 sendResponse 回复，不能立即回空包。
              if (ret === true) asyncListener = true;
              // MV3 监听器可直接返回 Promise 作为响应，需与 sendResponse 回调同等处理。
              else if (ret && typeof ret.then === 'function') {
                ret.then(function (r) {
                  if (!responded) { responded = true; __post({ t: 'ext-msg-reply', to: m.fromSeq, data: r }); }
                }, function () {
                  if (!responded) { responded = true; __post({ t: 'ext-msg-reply', to: m.fromSeq, data: undefined }); }
                });
              }
            } catch (e) {}
          });
          if (!responded && !asyncListener && m.needReply) {
            // 后台 3.99 MB 的 background.js 按模块逐步注册 onMessage 监听器：
            // 即使已有部分监听器，设置读取处理器也可能尚未注册。启动窗口内定时重投，
            // 避免内容脚本收到 undefined/null 空回复而报 settings-read-failed / 卡牌初始化失败。
            var retry = Number(m.__cgRetry || 0);
            if (__mode === 'background' && Date.now() - __bridgeCreatedAt < 12000 && retry < 4 && __deferredExtMsgs.length < 128) {
              var retryRaw = JSON.stringify(Object.assign({}, m, { __cgRetry: retry + 1 }));
              var entry = { raw: retryRaw, timer: 0 };
              entry.timer = setTimeout(function () {
                var idx = __deferredExtMsgs.indexOf(entry);
                if (idx >= 0) __deferredExtMsgs.splice(idx, 1);
                __deliverList([entry.raw]);
              }, 900);
              __deferredExtMsgs.push(entry);
            } else __post({ t: 'ext-msg-reply', to: m.fromSeq, data: undefined });
          }
          break;
        }
        case 'ext-msg-reply': {
          var rcb = m.to && __pending[m.to];
          if (rcb) {
            delete __pending[m.to];
            var data = m.data;
            if (typeof data === 'string') { try { data = JSON.parse(data); } catch (e) {} }
            rcb({ t: 'ext-msg-reply', seq: m.to, data: data });
          }
          break;
        }
        case 'install': {
          __fire(__installListeners, [{ reason: 'install' }]);
          try {
            window.dispatchEvent(new Event('install'));
            window.dispatchEvent(new Event('activate'));
          } catch (e) {}
          break;
        }
        case 'alarm':
          __fire(__alarmListeners, [{ name: m.name, scheduledTime: m.scheduledTime }]);
          break;
        case 'webrequest':
          __fire(__webRequestListeners, [{
            url: m.url, method: m.method, type: m.type, tabId: m.tabId || 0,
            stage: m.stage || 'onBeforeRequest', requestHeaders: m.requestHeaders,
            statusCode: m.statusCode, responseHeaders: m.responseHeaders, error: m.error
          }]);
          break;
        case 'ext-contextmenu-click':
          __fire(__contextMenuListeners, [m.item, __tabInfo(m.tab), m.onClickData]);
          break;
        case 'action-click':
          __fire(__actionListeners, [__tabInfo(m.tab), { pageUrl: m.tab && m.tab.url }]);
          break;
        case 'notification-click':
          __fire(__notificationListeners, [m.notificationId]);
          break;
        case 'ext-port-connect':
          __fire(__portListeners, [__makePort(m.portId, m.name, m.tab)]);
          break;
        case 'ext-port-message':
          if (__ports[m.portId]) {
            var pm = m.msg;
            if (typeof pm === 'string') { try { pm = JSON.parse(pm); } catch (e) {} }
            __fire(__ports[m.portId].__msgListeners, [pm, __ports[m.portId]]);
          }
          break;
        case 'ext-port-disconnect':
          if (__ports[m.portId]) {
            __fire(__ports[m.portId].__disconnectListeners, [__ports[m.portId]]);
            delete __ports[m.portId];
          }
          break;
        case 'ext-storage-changed':
          __fire(__storageListeners, [m.changes, m.area]);
          break;
        case 'ext-dnr-matched':
          __fire(__dnrListeners, [{ request: m.request, rule: m.rule }]);
          break;
        case 'ext-history-visited':
          __fire(__historyVisitedListeners, [m.item]);
          break;
        case 'ext-history-deleted':
          __fire(__historyDeletedListeners, [{ allHistory: false, urls: [m.url] }]);
          break;
        case 'ext-cookies-changed':
          __fire(__cookiesChangedListeners, [{ url: m.url, name: m.name, cause: 'explicit', removed: true }]);
          break;
      }
    };

    function __makePort(portId, name, tab) {
      var msgListeners = [], disconnectListeners = [];
      var port = {
        name: name || '',
        sender: { id: __id, tab: __tabInfo(tab), url: (tab && tab.url) || '' },
        __msgListeners: msgListeners,
        __disconnectListeners: disconnectListeners,
        postMessage: function (msg) { __post({ t: 'ext-port-message', portId: portId, msg: msg }); },
        disconnect: function () {
          __post({ t: 'ext-port-disconnect', portId: portId });
          __fire(disconnectListeners, [port]);
          delete __ports[portId];
        },
        onMessage: __event(msgListeners),
        onDisconnect: __event(disconnectListeners)
      };
      __ports[portId] = port;
      return port;
    }

    function __getURL(p) {
      var rel = String(p || '').replace(/^\/+/, '');
      // 宿主 http/https 页面使用同源 __cg_asset 端点，避免跨源虚拟源请求触发 LocalNetwork 权限弹窗与 CORS。
      if ((location.protocol === 'http:' || location.protocol === 'https:') && location.pathname.indexOf('/__cg_ext/') !== 0)
        return location.origin + '/__cg_asset?extId=' + encodeURIComponent(__id) + '&p=' + encodeURIComponent(rel);
      return __extOrigin + '/' + rel;
    }
    function __storage(area, op, payload, cb) {
      return __request({ t: 'ext-storage', area: area, op: op, payload: payload },
        function (m) { if (cb) cb(m && m.data); }, {}).then(function (m) { return m && m.data; });
    }
    function __sendMessage(msg, cb, tabId) {
      return __request({ t: 'ext-msg', msg: msg, needReply: true, tabId: tabId },
        function (m) { if (cb) cb(m && m.data); }, undefined).then(function (m) { return m && m.data; });
    }

    var __chrome = {};
    __chrome.runtime = {
      id: __id,
      getURL: __getURL,
      getManifest: function () { return __manifest; },
      getContexts: function (filter, cb) {
        var r = [{ contextType: __mode === 'background' ? 'background_page' : 'tab', documentUrl: location.href, tab: __selfTab }];
        if (cb) setTimeout(function () { cb(r); }, 0);
        return Promise.resolve(r);
      },
      sendMessage: function (a, b, c) {
        var msg, cb, tabId;
        if (typeof a === 'object' && a !== null && (b === undefined || typeof b === 'function')) { msg = a; cb = b; }
        else { tabId = a; msg = b; cb = c; }
        return __sendMessage(msg, cb, tabId);
      },
      onMessage: __event(__msgListeners),
      onMessageExternal: __event(__msgListeners),
      onInstalled: __event(__installListeners),
      onStartup: __event(__installListeners),
      onConnect: __event(__portListeners),
      onConnectExternal: __event(__portListeners),
      connect: function (info) {
        var portId = 'p' + (++__portSeq) + '_' + Math.random().toString(36).slice(2);
        __post({ t: 'ext-runtime-connect', op: 'connect', portId: portId, name: (info && info.name) || '' });
        return __makePort(portId, (info && info.name) || '', null);
      },
      getBackgroundPage: function (cb) { if (cb) setTimeout(function () { cb(window); }, 0); return window; },
      openOptionsPage: function () { __post({ t: 'ext-runtime-connect', op: 'openOptionsPage' }); return Promise.resolve(); },
      setUninstallURL: function () {},
      lastError: null
    };
    __chrome.extension = {
      id: __id, getURL: __getURL, sendMessage: __chrome.runtime.sendMessage,
      onMessage: __chrome.runtime.onMessage, onConnect: __chrome.runtime.onConnect,
      getViews: function () { return [window]; },
      isAllowedIncognitoAccess: function (cb) { if (cb) setTimeout(function () { cb(false); }, 0); },
      isAllowedFileSchemeAccess: function (cb) { if (cb) setTimeout(function () { cb(false); }, 0); }
    };

    function __storageApi(area) {
      return {
        get: function (k, c) { return __storage(area, 'get', k, c); },
        set: function (i, c) { return __storage(area, 'set', i, c); },
        remove: function (k, c) { return __storage(area, 'remove', k, c); },
        clear: function (c) { return __storage(area, 'clear', null, c); },
        getBytesInUse: function (k, c) { return __storage(area, 'getBytesInUse', k, c); },
        onChanged: __event(__storageListeners)
      };
    }
    __chrome.storage = {
      local: __storageApi('local'), sync: __storageApi('sync'),
      session: __storageApi('session'), managed: __storageApi('managed'),
      onChanged: __event(__storageListeners)
    };
    __chrome.i18n = {
      getMessage: function (key, subs) {
        var msg = __manifest && __manifest.__i18n && __manifest.__i18n[key];
        if (!msg) return __manifest && __manifest.name ? __manifest.name : key;
        if (typeof msg === 'object') msg = msg.message || key;
        if (subs) {
          var arr = Array.isArray(subs) ? subs : [subs];
          for (var i = 0; i < arr.length; i++)
            msg = String(msg).replace(new RegExp('\\$' + (i + 1), 'g'), String(arr[i]));
        }
        return msg;
      },
      getAcceptLanguages: function (c) {
        var r = [__manifest && __manifest.__acceptLanguage || 'zh-CN'];
        if (c) setTimeout(function () { c(r); }, 0);
        return Promise.resolve(r);
      },
      getUILanguage: function () { return (__manifest && __manifest.__acceptLanguage) || 'zh-CN'; },
      detectLanguage: function (text, cb) {
        var r = 'zh';
        if (cb) setTimeout(function () { cb(r); }, 0);
        return Promise.resolve(r);
      }
    };

    __chrome.tabs = {
      query: function (q, c) {
        return __request({ t: 'ext-tabs', op: 'query', query: q }, function (m) { if (c) c((m && m.data) || []); }, [])
          .then(function (m) { return (m && m.data) || []; });
      },
      get: function (id, c) {
        return __request({ t: 'ext-tabs', op: 'get', tabId: id }, function (m) { if (c) c(m && m.data); }, null)
          .then(function (m) { return m && m.data; });
      },
      getCurrent: function (c) {
        return __request({ t: 'ext-tabs', op: 'getCurrent', tabId: __selfTab.id }, function (m) {
          var r = (m && m.data) || __selfTab;
          if (c) c(r);
        }, __selfTab).then(function (m) { return (m && m.data) || __selfTab; });
      },
      create: function (p, cb) {
        return __request({ t: 'ext-tabs', op: 'create', url: p && p.url, active: p && p.active },
          function (m) { if (cb) cb(m && m.data); }, {}).then(function (m) { return m && m.data; });
      },
      update: function (id, p, cb) {
        return __request({ t: 'ext-tabs', op: 'update', tabId: id, props: p },
          function (m) { if (cb) cb(m && m.data); }, null).then(function (m) { return m && m.data; });
      },
      remove: function (id, cb) {
        return __request({ t: 'ext-tabs', op: 'remove', tabId: id }, function (m) { if (cb) cb(); }, null).then(function () {});
      },
      reload: function (id, p, cb) {
        return __request({ t: 'ext-tabs', op: 'reload', tabId: id, props: p }, function (m) { if (cb) cb(); }, null).then(function () {});
      },
      sendMessage: function (id, m, o, cb) {
        if (typeof o === 'function') cb = o;
        return __sendMessage(m, cb, id);
      },
      captureVisibleTab: function (w, o, cb) {
        __post({ t: 'ext-tabs', op: 'captureVisibleTab' });
        if (cb) setTimeout(function () { cb(''); }, 0);
        return Promise.resolve('');
      },
      onUpdated: __event([]), onRemoved: __event([]), onActivated: __event([]), onCreated: __event([]),
      onReplaced: __event([]), onHighlighted: __event([]), onMoved: __event([]), onAttached: __event([]),
      onDetached: __event([]), onZoomChange: __event([])
    };

    var __actionState = { badgeText: '', badgeColor: '#E81123', title: __manifest.name || '' };
    function __actionApi() {
      return {
        setBadgeText: function (d, cb) {
          var text = typeof d === 'string' ? d : (d && d.text) || '';
          var tabId = d && typeof d === 'object' ? d.tabId : null;
          __actionState.badgeText = String(text).slice(0, 4);
          __post({ t: 'ext-action', op: 'setBadgeText', text: __actionState.badgeText, tabId: tabId });
          if (cb) setTimeout(cb, 0);
          return Promise.resolve();
        },
        getBadgeText: function (d, cb) {
          if (cb) setTimeout(function () { cb(__actionState.badgeText); }, 0);
          return Promise.resolve(__actionState.badgeText);
        },
        setBadgeBackgroundColor: function (d, cb) {
          var color = typeof d === 'string' ? d : (d && d.color) || '#E81123';
          __actionState.badgeColor = color;
          __post({ t: 'ext-action', op: 'setBadgeBackgroundColor', color: color });
          if (cb) setTimeout(cb, 0);
          return Promise.resolve();
        },
        setTitle: function (d, cb) {
          var title = typeof d === 'string' ? d : (d && d.title) || '';
          __actionState.title = title;
          __post({ t: 'ext-action', op: 'setTitle', title: title });
          if (cb) setTimeout(cb, 0);
          return Promise.resolve();
        },
        setIcon: function (d, cb) {
          __post({ t: 'ext-action', op: 'setIcon', path: (d && d.path) || null });
          if (cb) setTimeout(cb, 0);
          return Promise.resolve();
        },
        enable: function (tabId, cb) { if (cb) setTimeout(cb, 0); return Promise.resolve(); },
        disable: function (tabId, cb) { if (cb) setTimeout(cb, 0); return Promise.resolve(); },
        onClicked: __event(__actionListeners)
      };
    }
    __chrome.action = __actionApi();
    __chrome.browserAction = __chrome.action;
    __chrome.pageAction = __chrome.action;

    var __alarms = {};
    __chrome.alarms = {
      create: function (name, info) {
        if (typeof name === 'object') { info = name; name = name.name || ''; }
        __alarms[name] = info || {};
        __post({ t: 'ext-alarm', op: 'create', name: name, delay: info && info.delayInMinutes, period: info && info.periodInMinutes, when: info && info.when });
      },
      get: function (name, cb) {
        var r = __alarms[name] ? { name: name } : undefined;
        if (cb) setTimeout(function () { cb(r); }, 0);
        return Promise.resolve(r);
      },
      clear: function (name, cb) {
        delete __alarms[name];
        __post({ t: 'ext-alarm', op: 'clear', name: name });
        if (cb) setTimeout(cb, 0);
      },
      clearAll: function (cb) {
        __alarms = {};
        __post({ t: 'ext-alarm', op: 'clearAll' });
        if (cb) setTimeout(cb, 0);
      },
      getAll: function (cb) {
        var r = Object.keys(__alarms).map(function (k) { return { name: k }; });
        if (cb) setTimeout(function () { cb(r); }, 0);
        return Promise.resolve(r);
      },
      onAlarm: __event(__alarmListeners)
    };

    __chrome.notifications = {
      create: function (id, o, cb) {
        __post({ t: 'ext-notification', op: 'create', id: id || ('n' + Date.now()), title: o && o.title, message: o && o.message, iconUrl: o && o.iconUrl });
        if (cb) setTimeout(function () { cb(id); }, 0);
        return new Promise(function (r) { setTimeout(function () { r(id); }, 0); });
      },
      clear: function (id, cb) {
        __post({ t: 'ext-notification', op: 'clear', id: id });
        if (cb) setTimeout(function () { cb(true); }, 0);
        return Promise.resolve(true);
      },
      getAll: function (cb) { if (cb) setTimeout(function () { cb({}); }, 0); return Promise.resolve({}); },
      onClicked: __event(__notificationListeners),
      onClosed: __event([]),
      onButtonClicked: __event([])
    };

    __chrome.contextMenus = {
      create: function (o, cb) {
        __post({ t: 'ext-contextmenu', op: 'create', item: o });
        if (cb) setTimeout(cb, 0);
      },
      update: function (id, o, cb) {
        __post({ t: 'ext-contextmenu', op: 'update', id: id, item: o });
        if (cb) setTimeout(cb, 0);
      },
      remove: function (id, cb) {
        __post({ t: 'ext-contextmenu', op: 'remove', id: id });
        if (cb) setTimeout(cb, 0);
      },
      removeAll: function (cb) {
        __post({ t: 'ext-contextmenu', op: 'removeAll' });
        if (cb) setTimeout(cb, 0);
      },
      onClicked: __event(__contextMenuListeners)
    };

    var __registeredScripts = {};
    __chrome.scripting = {
      executeScript: function (p) {
        return __request({ t: 'ext-script', op: 'execute', details: p }, null, []).then(function (m) { return (m && m.data) || []; });
      },
      insertCSS: function (p) {
        return __request({ t: 'ext-script', op: 'css', details: p }, null, undefined).then(function () {});
      },
      removeCSS: function () {
        return Promise.resolve();
      },
      getRegisteredContentScripts: function (filter, cb) {
        var ids = filter && filter.ids;
        var list = Object.keys(__registeredScripts).map(function (k) { return __registeredScripts[k]; })
          .filter(function (s) { return !ids || ids.indexOf(s.id) >= 0; });
        if (typeof filter === 'function') { cb = filter; ids = null; }
        if (cb) setTimeout(function () { cb(list); }, 0);
        return Promise.resolve(list);
      },
      registerContentScripts: function (scripts, cb) {
        (scripts || []).forEach(function (s) { if (s && s.id) __registeredScripts[s.id] = s; });
        if (cb) setTimeout(cb, 0);
        return Promise.resolve();
      },
      unregisterContentScripts: function (filter, cb) {
        var ids = filter && filter.ids;
        if (ids) ids.forEach(function (id) { delete __registeredScripts[id]; });
        else Object.keys(__registeredScripts).forEach(function (k) { delete __registeredScripts[k]; });
        if (cb) setTimeout(cb, 0);
        return Promise.resolve();
      },
      updateContentScripts: function (scripts, cb) {
        (scripts || []).forEach(function (s) { if (s && s.id) __registeredScripts[s.id] = s; });
        if (cb) setTimeout(cb, 0);
        return Promise.resolve();
      }
    };
    __chrome.webNavigation = {
      onBeforeNavigate: __event(__webNavListeners),
      onCommitted: __event(__webNavListeners),
      onCompleted: __event(__webNavListeners),
      onDOMContentLoaded: __event(__webNavListeners),
      onHistoryStateUpdated: __event(__webNavListeners),
      onErrorOccurred: __event(__webNavListeners),
      onTabReplaced: __event(__webNavListeners)
    };
    __chrome.commands = {
      onCommand: __event([]),
      getAll: function (cb) { if (cb) setTimeout(function () { cb([]); }, 0); return Promise.resolve([]); },
      update: function () { return Promise.resolve(); }
    };
    __chrome.windows = {
      WINDOW_ID_NONE: -1, WINDOW_ID_CURRENT: -2,
      onFocusChanged: __event([]), onCreated: __event([]), onRemoved: __event([]),
      getCurrent: function (cb) { var w = { id: 1, focused: true, type: 'normal', state: 'normal' }; if (cb) setTimeout(function () { cb(w); }, 0); return Promise.resolve(w); },
      getLastFocused: function (cb) { var w = { id: 1, focused: true, type: 'normal', state: 'normal' }; if (cb) setTimeout(function () { cb(w); }, 0); return Promise.resolve(w); },
      getAll: function (cb) { var w = [{ id: 1, focused: true, type: 'normal', state: 'normal' }]; if (cb) setTimeout(function () { cb(w); }, 0); return Promise.resolve(w); },
      get: function (id, cb) { var w = { id: id, focused: true, type: 'normal', state: 'normal' }; if (cb) setTimeout(function () { cb(w); }, 0); return Promise.resolve(w); },
      update: function (id, p, cb) { var w = { id: id, focused: true, type: 'normal', state: 'normal' }; if (cb) setTimeout(function () { cb(w); }, 0); return Promise.resolve(w); },
      create: function (p, cb) { var w = { id: 1, focused: true, type: 'normal', state: 'normal' }; if (cb) setTimeout(function () { cb(w); }, 0); return Promise.resolve(w); }
    };
    function __dataTypesAll() {
      return {
        appcache: true, cache: true, cacheStorage: true, cookies: true, downloads: true,
        fileSystems: true, formData: true, history: true, indexedDB: true, localStorage: true,
        serverBoundCertificates: true, serviceWorkers: true, webSQL: true
      };
    }
    __chrome.browsingData = {
      settings: {
        get: function (cb) {
          var s = {
            options: { since: 0, originTypes: { unprotectedWeb: true, protectedWeb: true, extension: true } },
            dataToRemove: __dataTypesAll(), dataRemovalPermitted: __dataTypesAll()
          };
          if (cb) setTimeout(function () { cb(s); }, 0);
          return Promise.resolve(s);
        }
      },
      remove: function (options, dataToRemove, cb) {
        return __request({ t: 'ext-browsingData', options: options || {}, dataTypes: dataToRemove || {} },
          function (m) { if (cb) cb(); }, null).then(function () {});
      },
      removeCache: function (options, cb) { return __chrome.browsingData.remove(options, { cache: true, cacheStorage: true }, cb); },
      removeCookies: function (options, cb) { return __chrome.browsingData.remove(options, { cookies: true }, cb); },
      removeDownloads: function (options, cb) { return __chrome.browsingData.remove(options, { downloads: true }, cb); },
      removeHistory: function (options, cb) { return __chrome.browsingData.remove(options, { history: true }, cb); },
      removeLocalStorage: function (options, cb) { return __chrome.browsingData.remove(options, { localStorage: true }, cb); },
      removeIndexedDB: function (options, cb) { return __chrome.browsingData.remove(options, { indexedDB: true }, cb); },
      removeServiceWorkers: function (options, cb) { return __chrome.browsingData.remove(options, { serviceWorkers: true }, cb); },
      removeFormData: function (options, cb) { return __chrome.browsingData.remove(options, { formData: true }, cb); },
      removeFileSystems: function (options, cb) { return __chrome.browsingData.remove(options, { fileSystems: true }, cb); }
    };

    function __historyQuery(q) {
      if (typeof q === 'string') return { text: q, maxResults: 100 };
      if (!q || typeof q !== 'object') return { text: '', maxResults: 100 };
      return { text: q.query || q.text || '', maxResults: q.maxResults || 100, startTime: q.startTime, endTime: q.endTime };
    }
    __chrome.history = {
      onVisited: __event(__historyVisitedListeners),
      onVisitRemoved: __event(__historyDeletedListeners),
      search: function (q, cb) {
        return __request({ t: 'ext-history', op: 'search', payload: __historyQuery(q) },
          function (m) { if (cb) cb((m && m.data) || []); }, [])
          .then(function (m) { return (m && m.data) || []; });
      },
      getVisits: function (details, cb) {
        var d = typeof details === 'string' ? { url: details } : (details || {});
        return __request({ t: 'ext-history', op: 'getVisits', payload: d },
          function (m) { if (cb) cb((m && m.data) || []); }, [])
          .then(function (m) { return (m && m.data) || []; });
      },
      addUrl: function (details, cb) {
        var d = typeof details === 'string' ? { url: details } : (details || {});
        if (cb) setTimeout(function () { cb(d); }, 0);
        return Promise.resolve(d);
      },
      deleteUrl: function (details, cb) {
        var d = typeof details === 'string' ? { url: details } : (details || {});
        return __request({ t: 'ext-history', op: 'deleteUrl', payload: d },
          function (m) { if (cb) cb(); }, null).then(function () {});
      },
      deleteRange: function (range, cb) {
        return __request({ t: 'ext-history', op: 'deleteRange', payload: range || {} },
          function (m) { if (cb) cb(); }, null).then(function () {});
      },
      deleteAll: function (cb) {
        return __request({ t: 'ext-history', op: 'deleteAll' },
          function (m) { if (cb) cb(); }, null).then(function () {});
      }
    };
    __chrome.topSites = {
      get: function (cb) {
        return __request({ t: 'ext-topSites' }, function (m) { if (cb) cb((m && m.data) || []); }, [])
          .then(function (m) { return (m && m.data) || []; });
      }
    };
    __chrome.search = {
      query: function (details, cb) {
        return __request({ t: 'ext-search', payload: details || {} },
          function (m) { if (cb) cb(); }, null).then(function () {});
      }
    };
    __chrome.cookies = {
      onChanged: __event(__cookiesChangedListeners),
      get: function (details, cb) {
        return __request({ t: 'ext-cookies', op: 'get', payload: details || {} },
          function (m) { if (cb) cb((m && m.data) || null); }, null)
          .then(function (m) { return (m && m.data) || null; });
      },
      getAll: function (details, cb) {
        return __request({ t: 'ext-cookies', op: 'getAll', payload: details || {} },
          function (m) { if (cb) cb((m && m.data) || []); }, [])
          .then(function (m) { return (m && m.data) || []; });
      },
      set: function (details, cb) {
        return __request({ t: 'ext-cookies', op: 'set', payload: details || {} },
          function (m) { if (cb) cb((m && m.data) || null); }, null)
          .then(function (m) { return (m && m.data) || null; });
      },
      remove: function (details, cb) {
        return __request({ t: 'ext-cookies', op: 'remove', payload: details || {} },
          function (m) { if (cb) cb((m && m.data) || null); }, null)
          .then(function (m) { return (m && m.data) || null; });
      },
      removeAll: function (details, cb) {
        return __request({ t: 'ext-cookies', op: 'removeAll', payload: details || {} },
          function (m) { if (cb) cb(); }, null).then(function () {});
      }
    };
    __chrome.downloads = {
      onChanged: __event([]), onCreated: __event([]), onErased: __event([]),
      search: function (q, cb) {
        return __request({ t: 'ext-downloads', op: 'search', payload: q || {} },
          function (m) { if (cb) cb((m && m.data) || []); }, [])
          .then(function (m) { return (m && m.data) || []; });
      },
      erase: function (o, cb) {
        return __request({ t: 'ext-downloads', op: 'erase', payload: o || {} },
          function (m) { if (cb) cb(); }, null).then(function () {});
      },
      download: function (o, cb) {
        var url = o && o.url;
        if (url) __post({ t: 'ext-tabs', op: 'create', url: url, active: false });
        if (cb) setTimeout(function () { cb(1); }, 0);
        return Promise.resolve(1);
      }
    };
    function __permList(p, key) {
      if (Array.isArray(p)) return key === 'permissions' ? p : [];
      return (p && Array.isArray(p[key])) ? p[key] : [];
    }
    __chrome.permissions = {
      contains: function (p, cb) {
        return __request({ t: 'ext-permissions', op: 'contains', permissions: __permList(p, 'permissions'), origins: __permList(p, 'origins') },
          function (m) { if (cb) cb(!!(m && m.data)); }, false).then(function (m) { return !!(m && m.data); });
      },
      request: function (p, cb) {
        return __request({ t: 'ext-permissions', op: 'request', permissions: __permList(p, 'permissions'), origins: __permList(p, 'origins') },
          function (m) { if (cb) cb(!!(m && m.data)); }, false).then(function (m) { return !!(m && m.data); });
      },
      remove: function (p, cb) {
        return __request({ t: 'ext-permissions', op: 'remove', permissions: __permList(p, 'permissions'), origins: __permList(p, 'origins') },
          function (m) { if (cb) cb(!!(m && m.data)); }, false).then(function (m) { return !!(m && m.data); });
      },
      getAll: function (cb) {
        return __request({ t: 'ext-permissions', op: 'getAll' }, function (m) { if (cb) cb((m && m.data) || {}); }, {})
          .then(function (m) { return (m && m.data) || {}; });
      }
    };
    __chrome.declarativeNetRequest = {
      MAX_NUMBER_OF_DYNAMIC_AND_SESSION_RULES: 5000,
      RuleActionType: { BLOCK: 'block', REDIRECT: 'redirect', ALLOW: 'allow', UPGRADE_SCHEME: 'upgradeScheme', MODIFY_HEADERS: 'modifyHeaders', ALLOW_ALL_REQUESTS: 'allowAllRequests' },
      ResourceType: { MAIN_FRAME: 'main_frame', SUB_FRAME: 'sub_frame', STYLESHEET: 'stylesheet', SCRIPT: 'script', IMAGE: 'image', FONT: 'font', OBJECT: 'object', XMLHTTPREQUEST: 'xmlhttprequest', PING: 'ping', CSP_REPORT: 'csp_report', MEDIA: 'media', WEBSOCKET: 'websocket', WEBTRANSPORT: 'webtransport', WEBBUNDLE: 'webbundle', OTHER: 'other' },
      HeaderOperation: { SET: 'set', APPEND: 'append', REMOVE: 'remove' },
      DomainType: { FIRST_PARTY: 'firstParty', THIRD_PARTY: 'thirdParty' },
      updateDynamicRules: function (o) {
        return __request({ t: 'ext-dnr', op: 'dynamic', addRules: o && o.addRules, removeRuleIds: o && o.removeRuleIds }, null, {})
          .then(function (m) { return (m && m.data) || {}; });
      },
      updateSessionRules: function (o) {
        return __request({ t: 'ext-dnr', op: 'session', addRules: o && o.addRules, removeRuleIds: o && o.removeRuleIds }, null, {})
          .then(function (m) { return (m && m.data) || {}; });
      },
      updateEnabledRulesets: function (o) {
        return __request({ t: 'ext-dnr', op: 'rulesets', enable: o && o.enableRulesetIds, disable: o && o.disableRulesetIds }, null, {})
          .then(function (m) { return (m && m.data) || {}; });
      },
      getDynamicRules: function (cb) {
        return __request({ t: 'ext-dnr', op: 'getDynamic' }, function (m) { if (cb) cb((m && m.data) || []); }, [])
          .then(function (m) { return (m && m.data) || []; });
      },
      getEnabledRulesets: function (cb) {
        return __request({ t: 'ext-dnr', op: 'getRulesets' }, function (m) { if (cb) cb((m && m.data) || []); }, [])
          .then(function (m) { return (m && m.data) || []; });
      },
      getSessionRules: function (cb) {
        return __request({ t: 'ext-dnr', op: 'getSession' }, function (m) { if (cb) cb((m && m.data) || []); }, [])
          .then(function (m) { return (m && m.data) || []; });
      },
      onRuleMatchedDebug: __event(__dnrListeners)
    };
    __chrome.webRequest = {
      onBeforeRequest: __event(__webRequestListeners, {
        addListener: function (fn, filter, extra) {
          __addListener(__webRequestListeners, fn);
          if (extra && extra.indexOf('blocking') >= 0)
            __post({ t: 'ext-webrequest', op: 'block', urls: filter && filter.urls, types: filter && filter.types });
        }
      }),
      onHeadersReceived: __event(__webRequestListeners, {
        addListener: function (fn, filter, extra) {
          __addListener(__webRequestListeners, fn);
          __post({ t: 'ext-webrequest', op: 'register', stage: 'onHeadersReceived', urls: filter && filter.urls, types: filter && filter.types, blocking: !!(extra && extra.indexOf('blocking') >= 0) });
        }
      }),
      onCompleted: __event(__webRequestListeners, {
        addListener: function (fn, filter) {
          __addListener(__webRequestListeners, fn);
          __post({ t: 'ext-webrequest', op: 'register', stage: 'onCompleted', urls: filter && filter.urls, types: filter && filter.types });
        }
      }),
      onErrorOccurred: __event(__webRequestListeners, {
        addListener: function (fn, filter) {
          __addListener(__webRequestListeners, fn);
          __post({ t: 'ext-webrequest', op: 'register', stage: 'onErrorOccurred', urls: filter && filter.urls, types: filter && filter.types });
        }
      }),
      onBeforeSendHeaders: __event(__webRequestListeners),
      onSendHeaders: __event(__webRequestListeners),
      onResponseStarted: __event(__webRequestListeners),
      onAuthRequired: __event(__webRequestListeners),
      OnBeforeRequestOptions: { BLOCKING: 'blocking' },
      OnBeforeSendHeadersOptions: { REQUEST_HEADERS: 'requestHeaders', EXTRA_HEADERS: 'extraHeaders', BLOCKING: 'blocking' },
      OnHeadersReceivedOptions: { RESPONSE_HEADERS: 'responseHeaders', EXTRA_HEADERS: 'extraHeaders', BLOCKING: 'blocking' },
      OnResponseStartedOptions: { RESPONSE_HEADERS: 'responseHeaders', EXTRA_HEADERS: 'extraHeaders' },
      BLOCKING: 'blocking'
    };
    if (__mode === 'background') {
      window.self = window;
      window.skipWaiting = function () { return Promise.resolve(); };
      window.clients = { matchAll: function () { return Promise.resolve([]); }, get: function () { return Promise.resolve(null); } };
      window.registration = { scope: __getURL('/'), update: function () { return Promise.resolve(); } };
    }
    // 低频心跳 POST：在没有 API 调用时领取宿主主动事件（storage.onChanged、runtime.connect、通知点击等）。
    // 多 iframe 页面若每个文档上下文每 250ms 轮询一次，会向 CEF IO 线程灌入每秒数百次请求，
    // 拖慢真实网页资源加载；因此内容脚本降频，后台上下文保持较低延迟。
    var __heartbeatLast = 0;
    setInterval(function () {
      // 隐藏标签页降频但不能完全停止，否则后台标签中的扩展消息/存储事件会永久丢失。
      var interval = __mode === 'background' ? 750
        : (document.visibilityState === 'hidden' ? 2000 : 1000);
      if (__heartbeatLast && Date.now() - __heartbeatLast < interval) return;
      __heartbeatLast = Date.now();
      if (!__outTimer && !__outQueue.length) __sendBatch(null);
    }, 500);

    window.__cgExtBridges[__id] = __chrome;
    return __chrome;
  };

  var __cgSeen = {};
  var __cgSeenCount = 0;
  window.__cgReceive = function (raw) {
    var key = (typeof raw === 'string') ? raw : JSON.stringify(raw);
    if (!key) return;
    if (__cgSeen[key]) return;
    __cgSeen[key] = 1;
    if (++__cgSeenCount > 2048) { __cgSeen = {}; __cgSeenCount = 0; }
    var m;
    try { m = (typeof raw === 'string') ? JSON.parse(raw) : raw; } catch (e) { return; }
    var fn = m && window.__cgExtReceivers && window.__cgExtReceivers[m.extId];
    if (fn) fn(raw);
  };

  // C# 可能在主世界或内容脚本隔离世界执行脚本，window.postMessage 会广播到同一 frame 的所有 JS 世界。
  // 不能按 ev.source !== window 过滤：跨世界的 Window 代理不是同一个 JS 对象引用。
  // __cgReceive 内置去重，保证同一消息经主通道与 postMessage 双投时仅处理一次。
  if (!window.__cgMessageListenerAdded) {
    window.__cgMessageListenerAdded = true;
    window.addEventListener('message', function (ev) {
      var data = ev.data;
      if (typeof data !== 'string' || data.indexOf('__CG_EXT_MSG__:') !== 0) return;
      try { window.__cgReceive(data.substring(15)); } catch (e) {}
    });
  }
})();
