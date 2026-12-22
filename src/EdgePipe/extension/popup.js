function refresh() {
  chrome.runtime.sendMessage({ type: "get_status" }, (res) => {
    if (!res) return;
    document.getElementById("dot").className = res.connected ? "dot on" : "dot";
    document.getElementById("status").textContent = res.lastStatus;
    document.getElementById("meta").textContent = `${res.wsUrl}\nID: ${res.extId}`;
  });
}
document.getElementById("reconnect").addEventListener("click", () => {
  chrome.runtime.sendMessage({ type: "reconnect" }, () => setTimeout(refresh, 300));
});
document.getElementById("disconnect").addEventListener("click", () => {
  chrome.runtime.sendMessage({ type: "disconnect" }, () => setTimeout(refresh, 150));
});
refresh();