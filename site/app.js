"use strict";
const tabs = Array.from(document.querySelectorAll('[role="tab"]'));
function selectExample(id, focus = false) {
  for (const tab of tabs) {
    const selected = tab.dataset.example === id;
    tab.setAttribute("aria-selected", String(selected));
    tab.tabIndex = selected ? 0 : -1;
    document.getElementById(tab.getAttribute("aria-controls")).hidden = !selected;
    if (selected && focus) tab.focus();
  }
}
for (const [index, tab] of tabs.entries()) {
  tab.addEventListener("click", () => selectExample(tab.dataset.example));
  tab.addEventListener("keydown", event => {
    let next;
    if (event.key === "ArrowRight") next = (index + 1) % tabs.length;
    else if (event.key === "ArrowLeft") next = (index + tabs.length - 1) % tabs.length;
    else if (event.key === "Home") next = 0;
    else if (event.key === "End") next = tabs.length - 1;
    else return;
    event.preventDefault();
    selectExample(tabs[next].dataset.example, true);
  });
}
for (const link of document.querySelectorAll("a[data-example]")) {
  link.addEventListener("click", () => selectExample(link.dataset.example));
}
const major = document.getElementById("major");
const command = document.getElementById("install-command");
major.addEventListener("change", () => {
  const version = major.value + ".0.0-preview." + command.dataset.preview;
  command.textContent = "dotnet add package EF.PostgresExtensions --version " + version;
  document.getElementById("nuget-version").href = "https://www.nuget.org/packages/EF.PostgresExtensions/" + version;
});
for (const button of document.querySelectorAll("[data-copy]")) {
  button.addEventListener("click", async () => {
    const target = document.getElementById(button.dataset.copy);
    try {
      await navigator.clipboard.writeText(target.textContent);
      button.textContent = "Copied";
      setTimeout(() => button.textContent = "Copy", 1600);
    } catch {
      const range = document.createRange();
      range.selectNodeContents(target);
      const selection = window.getSelection();
      selection.removeAllRanges();
      selection.addRange(range);
      button.textContent = "Select & copy";
      setTimeout(() => button.textContent = "Copy", 2200);
    }
  });
}
