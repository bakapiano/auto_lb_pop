importScripts("config.js");

let ws = null;
let enabled = true;
let connected = false;
let lastStatus = "Disconnected";
let heartbeatTimer = null;
let reconnectTimer = null;
let lastPopTabId = null;
let lastLoginTabId = null;

function isTorusLoginTab(t) {
  const u = ((t && (t.url || t.pendingUrl)) || "").toLowerCase();
  return (u.includes("login.microsoftonline.com") && u.includes("_msal%2f_popup") && u.includes("prompt=select_account"))
    || u.includes("/_public/_msalpopup");
}

function setBadge(ok) {
  chrome.action.setBadgeText({ text: ok ? "ON" : "OFF" });
  chrome.action.setBadgeBackgroundColor({ color: ok ? "#1a7f37" : "#cf222e" });
}

function clearTimers() {
  if (heartbeatTimer) { clearInterval(heartbeatTimer); heartbeatTimer = null; }
  if (reconnectTimer) { clearTimeout(reconnectTimer); reconnectTimer = null; }
}

function scheduleReconnect(delayMs) {
  if (!enabled || reconnectTimer) return;
  reconnectTimer = setTimeout(() => {
    reconnectTimer = null;
    connect();
  }, delayMs);
}

function connect() {
  if (!enabled) return;
  if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;

  const cfg = self.EDGEPIPE_CONFIG;
  const url = `${cfg.wsUrl}?token=${encodeURIComponent(cfg.token)}&extId=${encodeURIComponent(chrome.runtime.id)}`;
  lastStatus = "Connecting...";
  try {
    ws = new WebSocket(url);
  } catch (e) {
    lastStatus = "Error: " + String(e);
    setBadge(false);
    scheduleReconnect(5000);
    return;
  }

  ws.onopen = () => {
    connected = true;
    lastStatus = "Connected";
    setBadge(true);
    clearTimers();
    ws.send(JSON.stringify({ type: "hello", extId: chrome.runtime.id }));
    heartbeatTimer = setInterval(() => {
      if (ws && ws.readyState === WebSocket.OPEN) {
        ws.send(JSON.stringify({ type: "ping", ts: Date.now() }));
      }
    }, 20000);
  };

  ws.onmessage = async (ev) => {
    let msg;
    try { msg = JSON.parse(ev.data); } catch { return; }
    if (msg.type === "pong") return;
    if (!msg.id || !msg.action) return;

    try {
      const result = await handleCommand(msg.action, msg.params || {});
      if (ws && ws.readyState === WebSocket.OPEN) {
        ws.send(JSON.stringify({ id: msg.id, ok: true, result }));
      }
    } catch (err) {
      if (ws && ws.readyState === WebSocket.OPEN) {
        ws.send(JSON.stringify({ id: msg.id, ok: false, error: String(err && err.message ? err.message : err) }));
      }
    }
  };

  ws.onerror = () => { lastStatus = "Bridge unreachable"; };
  ws.onclose = () => {
    connected = false;
    ws = null;
    clearTimers();
    setBadge(false);
    lastStatus = enabled ? "Disconnected (retrying)" : "Paused";
    if (enabled) scheduleReconnect(5000);
  };
}

function disconnect() {
  enabled = false;
  clearTimers();
  if (ws) { try { ws.close(); } catch {} ws = null; }
  connected = false;
  lastStatus = "Paused";
  setBadge(false);
}

async function resolveTab(params) {
  if (params.tabId) return await chrome.tabs.get(Number(params.tabId));
  if (params.urlContains) {
    const all = await chrome.tabs.query({});
    const needle = String(params.urlContains).toLowerCase();
    const match = all.find(t => (t.url || "").toLowerCase().includes(needle));
    if (match) return match;
  }
  let tabs = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
  if (!tabs.length) tabs = await chrome.tabs.query({ active: true });
  if (!tabs.length) throw new Error("No active Edge tab found.");
  return tabs[0];
}

function waitForTabComplete(tabId, timeoutMs, expectNotUrl) {
  return new Promise((resolve) => {
    let done = false;
    let sawLoading = false;
    const finish = (timedOut) => {
      if (done) return;
      done = true;
      chrome.tabs.onUpdated.removeListener(onUpdated);
      clearTimeout(timer);
      resolve({ timedOut });
    };
    const onUpdated = (id, info, tab) => {
      if (id !== tabId) return;
      if (info.status === "loading") sawLoading = true;
      if (info.status === "complete") {
        if (!expectNotUrl || sawLoading || (tab && tab.url && tab.url !== expectNotUrl)) {
          finish(false);
        }
      }
    };
    chrome.tabs.onUpdated.addListener(onUpdated);
    const timer = setTimeout(() => finish(true), timeoutMs || 25000);
    if (!expectNotUrl) {
      chrome.tabs.get(tabId).then(t => { if (t && t.status === "complete") finish(false); }).catch(() => {});
    }
  });
}

async function clickInTab(tabId, selector, text, waitMs) {
  const exec = await chrome.scripting.executeScript({
    target: { tabId, allFrames: true },
    world: "MAIN",
    args: [selector || "", text || "", Number(waitMs || 10000)],
    func: async (sel, txt, timeout) => {
      const norm = (s) => (s || "").replace(/\s+/g, " ").trim().toLowerCase();
      const targetText = norm(txt);
      const isVisible = (el) => {
        if (!el) return false;
        const style = window.getComputedStyle(el);
        if (style.display === "none" || style.visibility === "hidden" || style.opacity === "0") return false;
        const rect = el.getBoundingClientRect();
        return rect.width > 0 && rect.height > 0;
      };
      const labelOf = (el) => norm(el.innerText || el.textContent || el.getAttribute("aria-label") || el.getAttribute("title") || "");
      const findTarget = () => {
        if (sel) {
          const matches = Array.from(document.querySelectorAll(sel)).filter(isVisible);
          if (!targetText) return matches[0] || null;
          return matches.find(el => labelOf(el) === targetText)
            || matches.find(el => labelOf(el).includes(targetText))
            || null;
        }
        if (targetText) {
          const tiers = [
            "button, [role='button'], input[type='button'], input[type='submit']",
            "a, [role='menuitem'], [role='option']",
            "span, div"
          ];
          for (const tier of tiers) {
            const list = Array.from(document.querySelectorAll(tier)).filter(isVisible);
            const exact = list.find(el => labelOf(el) === targetText);
            if (exact) return exact;
            const partial = list.find(el => {
              const l = labelOf(el);
              return l.length > 0 && l.length <= 80 && l.includes(targetText);
            });
            if (partial) return partial;
          }
        }
        return null;
      };

      const deadline = Date.now() + timeout;
      while (Date.now() <= deadline) {
        const el = findTarget();
        if (el) {
          el.scrollIntoView({ block: "center", inline: "center" });
          const rect = el.getBoundingClientRect();
          const cx = rect.left + rect.width / 2;
          const cy = rect.top + rect.height / 2;
          const opts = { bubbles: true, cancelable: true, view: window, clientX: cx, clientY: cy, button: 0, buttons: 1 };
          try { el.focus(); } catch {}
          try { el.dispatchEvent(new PointerEvent("pointerdown", opts)); } catch {}
          try { el.dispatchEvent(new MouseEvent("mousedown", opts)); } catch {}
          try { el.dispatchEvent(new PointerEvent("pointerup", { ...opts, buttons: 0 })); } catch {}
          try { el.dispatchEvent(new MouseEvent("mouseup", { ...opts, buttons: 0 })); } catch {}
          el.click();
          return {
            clicked: true,
            frameUrl: location.href,
            tag: el.tagName,
            disabled: Boolean(el.disabled || el.getAttribute("aria-disabled") === "true"),
            ariaExpanded: el.getAttribute("aria-expanded"),
            text: (el.innerText || el.getAttribute("aria-label") || el.getAttribute("title") || "").trim().slice(0, 120),
            outerHtml: (el.outerHTML || "").slice(0, 400)
          };
        }
        await new Promise(r => setTimeout(r, 250));
      }
      return { clicked: false, frameUrl: location.href, reason: "Element not found within timeout" };
    }
  });
  const hit = (exec || []).map(r => r.result).find(r => r && r.clicked);
  if (hit) return hit;
  return exec && exec[0] ? exec[0].result : { clicked: false, reason: "No script result" };
}

async function inspectInTab(tabId, text, selector) {
  const exec = await chrome.scripting.executeScript({
    target: { tabId, allFrames: true },
    world: "MAIN",
    args: [selector || "", text || ""],
    func: (sel, txt) => {
      const norm = (s) => (s || "").replace(/\s+/g, " ").trim().toLowerCase();
      const needle = norm(txt);
      const q = sel || "button, a, [role='button'], [role='menuitem'], [role='dialog']";
      const items = Array.from(document.querySelectorAll(q))
        .filter(el => !needle || norm(el.innerText || el.textContent || el.getAttribute("aria-label") || el.getAttribute("title") || "").includes(needle))
        .slice(0, 15)
        .map(el => ({
          tag: el.tagName,
          id: el.id || "",
          cls: (el.className || "").toString().slice(0, 120),
          disabled: Boolean(el.disabled || el.getAttribute("aria-disabled") === "true"),
          ariaExpanded: el.getAttribute("aria-expanded"),
          ariaControls: el.getAttribute("aria-controls"),
          href: el.getAttribute("href"),
          text: (el.innerText || el.textContent || "").replace(/\s+/g, " ").trim().slice(0, 150),
          html: (el.outerHTML || "").slice(0, 500)
        }));
      const iframes = Array.from(document.querySelectorAll("iframe")).map(f => ({ src: f.src || "", title: f.title || "" }));
      return { frameUrl: location.href, matches: items, iframes };
    }
  });
  return (exec || []).map(r => r.result).filter(Boolean);
}

async function handleCommand(action, params) {
  switch (action) {
    case "ping":
      return { pong: true, extId: chrome.runtime.id, ts: Date.now() };
    case "reload":
      setTimeout(() => chrome.runtime.reload(), 150);
      return { reloading: true };
    case "list_tabs": {
      const tabs = await chrome.tabs.query({});
      return tabs.map(t => ({ id: t.id, windowId: t.windowId, active: t.active, title: t.title || "", url: t.url || "" }));
    }
    case "close_tab": {
      const tab = await resolveTab(params);
      await chrome.tabs.remove(tab.id);
      return { closed: tab.id };
    }
    case "open_tab": {
      if (!params.url) throw new Error("Missing url");
      const created = await chrome.tabs.create({ url: params.url, active: params.active !== false });
      if (params.focus !== false && created.windowId) await chrome.windows.update(created.windowId, { focused: true });
      return { id: created.id, windowId: created.windowId, url: params.url };
    }
    case "navigate": {
      if (!params.url) throw new Error("Missing url");
      const tab = await resolveTab(params);
      await chrome.tabs.update(tab.id, { url: params.url, active: true });
      if (params.focus !== false && tab.windowId) await chrome.windows.update(tab.windowId, { focused: true });
      const needWait = params.waitComplete !== false || Boolean(params.clickText || params.clickSelector);
      let loadInfo = null;
      if (needWait) loadInfo = await waitForTabComplete(tab.id, Number(params.loadTimeoutMs || 25000));
      let clickResult = null;
      if (params.clickText || params.clickSelector) {
        clickResult = await clickInTab(tab.id, params.clickSelector, params.clickText, params.waitMs || 15000);
      }
      const updated = await chrome.tabs.get(tab.id);
      return { tabId: updated.id, title: updated.title || "", url: updated.url || params.url, loadInfo, clickResult };
    }
    case "click": {
      const tab = await resolveTab(params);
      if (params.focus !== false && tab.windowId) {
        await chrome.tabs.update(tab.id, { active: true });
        await chrome.windows.update(tab.windowId, { focused: true });
      }
      const clickResult = await clickInTab(tab.id, params.clickSelector || params.selector, params.clickText || params.text, params.waitMs || 10000);
      return { tabId: tab.id, url: tab.url || "", clickResult };
    }
    case "pop_torus": {
      let targetUrl = params.url ? String(params.url) : "";
      let targetOrigin = "";
      let targetPath = "";
      let targetPrId = "";
      const parseTarget = (u) => {
        targetOrigin = "";
        targetPath = "";
        targetPrId = "";
        if (!u) return;
        try {
          const parsed = new URL(u);
          targetOrigin = parsed.origin.toLowerCase();
          targetPath = parsed.pathname + parsed.search + parsed.hash;
          const m = parsed.pathname.match(/\/pullrequest\/(\d+)/i);
          if (m) targetPrId = m[1];
        } catch {}
      };
      parseTarget(targetUrl);

      let tab = null;
      if (params.tabId || params.urlContains) {
        tab = await resolveTab(params);
      } else {
        const all = await chrome.tabs.query({});
        // If target is https://dev.azure.com/<org>/<rest> and an existing tab is on https://<org>.visualstudio.com,
        // rewrite to the open tab's origin so we avoid cross-origin redirect bounces and keep same-origin FPS SPA.
        if (targetUrl && targetOrigin === "https://dev.azure.com") {
          const mOrg = targetPath.match(/^\/([^/]+)(\/.*)$/);
          if (mOrg) {
            const legacyOrigin = `https://${mOrg[1].toLowerCase()}.visualstudio.com`;
            if (all.some(t => (t.url || "").toLowerCase().startsWith(legacyOrigin))) {
              targetUrl = legacyOrigin + mOrg[2];
              parseTarget(targetUrl);
            }
          }
        }
        const sameOrigin = (t) => targetOrigin && (t.url || "").toLowerCase().startsWith(targetOrigin);
        const isAdo = (t) => {
          const u = (t.url || "").toLowerCase();
          return u.includes("visualstudio.com") || u.includes("dev.azure.com");
        };
        tab = (lastPopTabId && all.find(t => t.id === lastPopTabId && (!targetOrigin || sameOrigin(t) || isAdo(t))))
          || all.find(t => t.active && sameOrigin(t))
          || all.find(t => sameOrigin(t))
          || all.find(t => t.active && isAdo(t))
          || all.find(t => isAdo(t))
          || all.find(t => t.active && t.url && !t.url.startsWith("edge://"))
          || await resolveTab(params);
      }
      lastPopTabId = tab.id;

      await chrome.tabs.update(tab.id, { active: true });
      if (params.focus !== false && tab.windowId) await chrome.windows.update(tab.windowId, { focused: true });

      let navMode = "already_there";
      const curUrl = tab.url || "";
      const samePrAlready = targetPrId && curUrl.toLowerCase().includes(`/pullrequest/${targetPrId}`);
      if (targetUrl && curUrl !== targetUrl && !samePrAlready) {
        let curOrigin = "";
        try { curOrigin = new URL(curUrl).origin.toLowerCase(); } catch {}
        if (targetOrigin && curOrigin === targetOrigin && targetPath) {
          navMode = "spa_attempt";
          try {
            const marker = Date.now();
            const spaExec = await chrome.scripting.executeScript({
              target: { tabId: tab.id },
              world: "MAIN",
              args: [targetPath, targetUrl, marker],
              func: (relPath, fullUrl, mk) => {
                window.__edgepipeSpaMarker = mk;
                try {
                  if (window.LWL && typeof window.LWL.req === "function") {
                    const ctx = window.LWL.req("VSS/Platform/Context");
                    const fps = window.LWL.req("VSS/Platform/FPS");
                    if (ctx && typeof ctx.getService === "function" && fps && typeof fps.FastPageSwitch === "function") {
                      fps.FastPageSwitch(ctx, relPath, true);
                      return { method: "ado_fps_spa", ok: true };
                    }
                  }
                } catch (e) {
                  return { method: "ado_fps_error", ok: false, error: String(e) };
                }
                return { method: "no_fps", ok: false };
              }
            });
            const spaRes = spaExec && spaExec[0] ? spaExec[0].result : null;
            let moved = false;
            if (spaRes && spaRes.ok) {
              const navDeadline = Date.now() + 8000;
              while (Date.now() <= navDeadline) {
                const tNow = await chrome.tabs.get(tab.id);
                const uNow = (tNow.url || "").toLowerCase();
                if ((targetPrId && uNow.includes(`/pullrequest/${targetPrId}`)) || (tNow.url && tNow.url !== curUrl)) {
                  moved = true;
                  if (tNow.status !== "complete") {
                    navMode = "ado_fps_reload";
                    await waitForTabComplete(tab.id, Math.min(Number(params.loadTimeoutMs || 25000), 3000));
                  } else {
                    const chk = await chrome.scripting.executeScript({
                      target: { tabId: tab.id },
                      world: "MAIN",
                      args: [marker],
                      func: (mk) => window.__edgepipeSpaMarker === mk
                    });
                    const intact = Boolean(chk && chk[0] && chk[0].result);
                    navMode = intact ? "ado_fps_spa" : "ado_fps_reload";
                  }
                  break;
                }
                await new Promise(r => setTimeout(r, 150));
              }
            }
            if (!moved) {
              navMode = "tabs_update_fallback";
              const waitP = waitForTabComplete(tab.id, Number(params.loadTimeoutMs || 25000), curUrl);
              await chrome.tabs.update(tab.id, { url: targetUrl, active: true });
              await waitP;
            }
          } catch {
            navMode = "tabs_update_fallback";
            const waitP = waitForTabComplete(tab.id, Number(params.loadTimeoutMs || 25000), curUrl);
            await chrome.tabs.update(tab.id, { url: targetUrl, active: true });
            await waitP;
          }
        } else {
          navMode = "tabs_update";
          const waitP = waitForTabComplete(tab.id, Number(params.loadTimeoutMs || 25000), curUrl);
          await chrome.tabs.update(tab.id, { url: targetUrl, active: true });
          await waitP;
        }
      }

      if (navMode === "ado_fps_spa") {
        await new Promise(r => setTimeout(r, 700));
      }

      const allBefore = await chrome.tabs.query({});
      const beforeTabsMap = new Map(allBefore.map(t => [t.id, t.url || t.pendingUrl || ""]));
      const staleLoginTabs = allBefore.filter(t => t.id !== tab.id && (t.id === lastLoginTabId || isTorusLoginTab(t)));
      const reuseTab = staleLoginTabs.find(t => t.id === lastLoginTabId && t.windowId === tab.windowId)
        || staleLoginTabs.find(t => t.windowId === tab.windowId)
        || null;
      if (reuseTab) {
        try {
          await chrome.scripting.executeScript({
            target: { tabId: reuseTab.id },
            world: "MAIN",
            func: () => { window.name = "__edgepipe_torus_pop__"; }
          });
        } catch {}
      }

      const runPopClick = async () => {
        const exec = await chrome.scripting.executeScript({
          target: { tabId: tab.id },
          world: "MAIN",
          args: [Number(params.waitMs || 15000), targetPrId],
          func: async (timeout, expectedPrId) => {
            const norm = (s) => (s || "").replace(/\s+/g, " ").trim().toLowerCase();
            const sleep = (ms) => new Promise(r => setTimeout(r, ms));
            const deadline = Date.now() + timeout;
            let btn = null;
            let satisfiedSince = 0;
            let headerReadySince = 0;
            while (Date.now() <= deadline) {
              if (expectedPrId && !location.pathname.toLowerCase().includes(`/pullrequest/${expectedPrId}`)) {
                await sleep(200);
                continue;
              }
              const buttons = Array.from(document.querySelectorAll("button"));
              btn = buttons.find(b => norm(b.innerText) === "proof of presence");
              if (btn) break;

              const bodyText = (document.body && document.body.innerText) || "";
              const prDomReady = !expectedPrId
                || bodyText.includes(`!${expectedPrId}`)
                || bodyText.toLowerCase().includes(`pull request ${expectedPrId}`);
              if (prDomReady) {
                if (/proof of presence policy satisfied/i.test(bodyText)) {
                  if (!satisfiedSince) satisfiedSince = Date.now();
                  if (Date.now() - satisfiedSince >= 700) {
                    return { ok: true, skipped: true, step: "already_popped", reason: "Proof of presence policy already satisfied" };
                  }
                }
                const hasPrAction = buttons.some(b => {
                  const t = norm(b.innerText);
                  return t === "approve" || t === "approved" || t === "complete" || t === "set auto-complete" || t === "cancel auto-complete" || t === "reactivate" || t === "publish";
                });
                if (hasPrAction) {
                  if (!headerReadySince) headerReadySince = Date.now();
                  if (Date.now() - headerReadySince >= 3500) {
                    return { ok: true, skipped: true, step: "already_popped", reason: "PR loaded with no Proof of presence button (already satisfied or not required)" };
                  }
                }
              }
              await sleep(250);
            }
            if (!btn) return { ok: false, step: "find_pop_button", reason: "Proof of presence button not found (maybe already verified or no PoP required)" };

            const beforeExp = btn.getAttribute("aria-expanded");
            btn.scrollIntoView({ block: "center" });
            if (beforeExp !== "true") btn.click();

            let torus = null;
            const menuDeadline = Date.now() + 5000;
            while (Date.now() <= menuDeadline) {
              const rows = Array.from(document.querySelectorAll("#__bolt-pop-tenants-menu tr[role='menuitem'], [role='menuitem']"));
              torus = rows.find(r => norm(r.innerText) === "torus");
              if (torus) break;
              await sleep(150);
            }
            if (!torus) return { ok: false, step: "find_torus_item", beforeExp };

            const origOpen = window.open;
            let openRestored = false;
            let openIntercepted = false;
            const restoreOpen = () => {
              if (openRestored) return;
              openRestored = true;
              if (window.open === wrappedOpen) window.open = origOpen;
            };
            const wrappedOpen = function (url) {
              const s = url ? String(url) : "";
              if (!s || /^about:blank$/i.test(s) || /login\.microsoftonline\.com|visualstudio\.com|dev\.azure\.com/i.test(s)) {
                openIntercepted = true;
                restoreOpen();
                // Use a fixed target name and omit window features so Edge reuses the same
                // normal tab inside the current Edge window instead of spawning extra tabs/popups.
                return origOpen.call(window, url, "__edgepipe_torus_pop__");
              }
              return origOpen.apply(window, arguments);
            };
            window.open = wrappedOpen;
            setTimeout(restoreOpen, 4000);

            const inner = torus.querySelector("span, div, td") || torus;
            const r = inner.getBoundingClientRect();
            const o = { bubbles: true, cancelable: true, view: window, clientX: r.left + 10, clientY: r.top + 10, button: 0 };
            torus.focus();
            inner.dispatchEvent(new MouseEvent("mousedown", o));
            inner.dispatchEvent(new MouseEvent("mouseup", o));
            inner.click();
            await sleep(50);
            return { ok: true, clickedTorus: true, torusId: torus.id, openIntercepted };
          }
        });
        return exec && exec[0] ? exec[0].result : null;
      };

      let popRes = await runPopClick();
      if (!popRes) {
        await waitForTabComplete(tab.id, 15000);
        await new Promise(r => setTimeout(r, 800));
        popRes = await runPopClick();
      }
      if (!popRes || !popRes.ok) return { tabId: tab.id, navMode, url: targetUrl || tab.url, popRes };
      if (popRes.skipped) {
        const cur = await chrome.tabs.get(tab.id);
        return { tabId: cur.id, navMode, title: cur.title || "", url: cur.url || "", popRes, skipped: true };
      }

      const defaultAcc = (self.EDGEPIPE_CONFIG && self.EDGEPIPE_CONFIG.defaultAccountEmail) || "";
      const accountEmail = (params.accountEmail === undefined || params.accountEmail === null)
        ? defaultAcc
        : String(params.accountEmail);

      let accountClick = null;
      let loginTabId = null;
      let loginWindowId = null;
      let loginTabMode = null;
      const popupDeadline = Date.now() + 10000;
      while (Date.now() <= popupDeadline) {
        const curTabs = await chrome.tabs.query({});
        const hit = curTabs.find(t => {
          const uRaw = t.url || t.pendingUrl || "";
          const u = uRaw.toLowerCase();
          if (!u.includes("login.microsoftonline.com")) return false;
          if (!beforeTabsMap.has(t.id)) return true;
          if (reuseTab && t.id === reuseTab.id && uRaw !== beforeTabsMap.get(t.id)) return true;
          return false;
        });
        if (hit) {
          const reusedExisting = beforeTabsMap.has(hit.id);
          loginTabId = hit.id;
          loginWindowId = hit.windowId;
          let waitExpectNotUrl;
          if (reusedExisting) {
            waitExpectNotUrl = beforeTabsMap.get(hit.id) || undefined;
          } else if (hit.url && !hit.url.toLowerCase().includes("login.microsoftonline.com")) {
            waitExpectNotUrl = hit.url;
          }

          if (hit.windowId === tab.windowId) {
            loginTabMode = reusedExisting ? "reused_login_tab" : "same_window_tab";
          } else {
            let movedToSame = false;
            try {
              const moved = await chrome.tabs.move(hit.id, { windowId: tab.windowId, index: -1 });
              if (moved && moved.windowId === tab.windowId) {
                loginWindowId = moved.windowId;
                loginTabMode = "moved_to_same_window";
                movedToSame = true;
              }
            } catch {}
            if (!movedToSame) {
              const authUrl = hit.url || hit.pendingUrl || "";
              if (authUrl) {
                const created = await chrome.tabs.create({ windowId: tab.windowId, url: authUrl, active: true });
                loginTabId = created.id;
                loginWindowId = created.windowId;
                loginTabMode = "reopened_in_same_window";
                waitExpectNotUrl = undefined;
              } else {
                loginTabMode = "popup_window";
              }
            }
          }

          lastLoginTabId = loginTabId;
          for (const stale of staleLoginTabs) {
            if (stale.id !== loginTabId && stale.id !== tab.id) {
              try { await chrome.tabs.remove(stale.id); } catch {}
            }
          }

          try {
            await chrome.tabs.update(loginTabId, { active: true });
            if (loginWindowId) await chrome.windows.update(loginWindowId, { focused: true });
          } catch {}

          await waitForTabComplete(loginTabId, 10000, waitExpectNotUrl);

          if (accountEmail) {
            const sel = `[data-test-id="${accountEmail}"], .table[role="button"]`;
            try {
              accountClick = await clickInTab(loginTabId, sel, accountEmail, 8000);
            } catch (e) {
              await new Promise(r => setTimeout(r, 500));
              try {
                accountClick = await clickInTab(loginTabId, sel, accountEmail, 5000);
              } catch (e2) {
                accountClick = { clicked: false, reason: String(e2 && e2.message ? e2.message : e2) };
              }
            }
          }
          break;
        }
        await new Promise(r => setTimeout(r, 250));
      }

      const updated = await chrome.tabs.get(tab.id);
      return {
        tabId: updated.id,
        navMode,
        title: updated.title || "",
        url: updated.url || "",
        popRes,
        loginTabId,
        loginWindowId,
        sameWindow: Boolean(loginWindowId && loginWindowId === tab.windowId),
        loginTabMode,
        accountClick
      };
    }
    case "hover": {
      const tab = await resolveTab(params);
      if (params.focus !== false && tab.windowId) {
        await chrome.tabs.update(tab.id, { active: true });
        await chrome.windows.update(tab.windowId, { focused: true });
      }
      const exec = await chrome.scripting.executeScript({
        target: { tabId: tab.id, allFrames: true },
        world: "MAIN",
        args: [params.clickSelector || params.selector || "", params.clickText || params.text || ""],
        func: async (sel, txt) => {
          const norm = (s) => (s || "").replace(/\s+/g, " ").trim().toLowerCase();
          const needle = norm(txt);
          const q = sel || "button, [role='button'], a, div";
          const isVis = (el) => {
            const st = getComputedStyle(el);
            const r = el.getBoundingClientRect();
            return st.display !== "none" && st.visibility !== "hidden" && r.width > 0 && r.height > 0;
          };
          const list = Array.from(document.querySelectorAll(q)).filter(isVis);
          const el = list.find(e => norm(e.innerText || e.getAttribute("aria-label") || "") === needle)
            || list.find(e => norm(e.innerText || e.getAttribute("aria-label") || "").includes(needle));
          if (!el) return { hovered: false, frameUrl: location.href };
          el.scrollIntoView({ block: "center" });
          const r = el.getBoundingClientRect();
          const o = { bubbles: true, cancelable: true, view: window, clientX: r.left + r.width / 2, clientY: r.top + r.height / 2 };
          el.dispatchEvent(new PointerEvent("pointerover", o));
          el.dispatchEvent(new PointerEvent("pointerenter", { ...o, bubbles: false }));
          el.dispatchEvent(new MouseEvent("mouseover", o));
          el.dispatchEvent(new MouseEvent("mouseenter", { ...o, bubbles: false }));
          await new Promise(res => setTimeout(res, 600));
          const menus = Array.from(document.querySelectorAll("[role='menu'], [role='menuitem'], [role='dialog'], .bolt-callout, .bolt-menu, button, a"))
            .filter(isVis)
            .map(e => ({ tag: e.tagName, role: e.getAttribute("role"), text: (e.innerText || e.textContent || "").replace(/\s+/g, " ").trim().slice(0, 120), html: (e.outerHTML || "").slice(0, 300) }))
            .filter(x => /torus|proof|presence|auth|smart|pop|verify/i.test(x.text + " " + x.html))
            .slice(0, 20);
          return { hovered: true, tag: el.tagName, text: (el.innerText || "").trim().slice(0, 80), html: (el.outerHTML || "").slice(0, 400), menus };
        }
      });
      return (exec || []).map(r => r.result).filter(Boolean);
    }
    case "inspect": {
      const tab = await resolveTab(params);
      const frames = await inspectInTab(tab.id, params.clickText || params.text || "", params.clickSelector || params.selector || "");
      return { tabId: tab.id, url: tab.url || "", frames };
    }
    case "get_text": {
      const tab = await resolveTab(params);
      const maxChars = Number(params.maxChars || 4000);
      const exec = await chrome.scripting.executeScript({
        target: { tabId: tab.id },
        args: [params.selector || "", maxChars],
        func: (sel, max) => {
          const el = sel ? document.querySelector(sel) : document.body;
          const text = el ? (el.innerText || el.textContent || "") : "";
          return { title: document.title, url: location.href, text: text.slice(0, max) };
        }
      });
      return exec && exec[0] ? exec[0].result : {};
    }
    default:
      throw new Error("Unknown action: " + action);
  }
}

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (msg && msg.type === "get_status") {
    sendResponse({ enabled, connected, lastStatus, extId: chrome.runtime.id, wsUrl: self.EDGEPIPE_CONFIG.wsUrl });
    return true;
  }
  if (msg && msg.type === "reconnect") {
    enabled = true;
    if (ws) { try { ws.close(); } catch {} ws = null; }
    connect();
    sendResponse({ ok: true });
    return true;
  }
  if (msg && msg.type === "disconnect") {
    disconnect();
    sendResponse({ ok: true });
    return true;
  }
  return false;
});

chrome.runtime.onInstalled.addListener(() => connect());
chrome.runtime.onStartup.addListener(() => connect());
chrome.tabs.onActivated.addListener(() => { if (enabled) connect(); });
chrome.tabs.onUpdated.addListener((_id, info) => { if (enabled && info.status === "complete") connect(); });
chrome.windows.onFocusChanged.addListener((winId) => { if (enabled && winId !== chrome.windows.WINDOW_ID_NONE) connect(); });
setBadge(false);
connect();