// Douze documentation: theme toggle, mobile navigation, copy buttons, outline tracking and search.

const root = document.documentElement;

// Theme

function currentTheme() {
  return root.dataset.theme || (matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light");
}

document.querySelector("[data-theme-toggle]")?.addEventListener("click", () => {
  const next = currentTheme() === "dark" ? "light" : "dark";
  root.dataset.theme = next;
  try { localStorage.setItem("douze-theme", next); } catch {}
});

// Mobile navigation

const menu = document.querySelector("[data-menu]");
const sidebar = document.getElementById("sidebar");
function setNavOpen(open) {
  document.body.classList.toggle("nav-open", open);
  menu?.setAttribute("aria-expanded", String(open));
}
menu?.addEventListener("click", () => {
  setNavOpen(!document.body.classList.contains("nav-open"));
});
document.addEventListener("click", (event) => {
  if (document.body.classList.contains("nav-open") && !event.target.closest(".sidebar, [data-menu]")) {
    setNavOpen(false);
  }
});
sidebar?.addEventListener("click", (event) => {
  if (event.target.closest("a")) setNavOpen(false);
});
matchMedia("(min-width: 961px)").addEventListener("change", (event) => {
  if (event.matches) setNavOpen(false);
});
document.querySelector(".sidebar__nav [aria-current='page']")?.scrollIntoView({ block: "center" });

// Copy buttons: the highlight step's buttons carry the code, the home page's copy their sibling command.

async function copy(button, text) {
  try {
    await navigator.clipboard.writeText(text);
    const label = button.textContent;
    button.textContent = "Copied";
    button.classList.add("is-copied");
    setTimeout(() => { button.textContent = label; button.classList.remove("is-copied"); }, 1600);
  } catch {}
}

document.addEventListener("click", (event) => {
  const codeButton = event.target.closest(".code-copy");
  if (codeButton) copy(codeButton, codeButton.dataset.code ?? "");
  const copyButton = event.target.closest("[data-copy]");
  if (copyButton) copy(copyButton, copyButton.closest("[data-copy-root]")?.querySelector("code")?.textContent ?? "");
});

// Outline: highlight the section being read.

const outlineLinks = [...document.querySelectorAll(".outline a")];
if (outlineLinks.length) {
  const targets = outlineLinks.map((a) => document.getElementById(decodeURIComponent(a.hash.slice(1)))).filter(Boolean);
  const update = () => {
    let active = targets[0];
    // A heading in a tab that is not selected has no box.
    for (const t of targets) if (t.getClientRects().length && t.getBoundingClientRect().top < 120) active = t;
    outlineLinks.forEach((a) => a.classList.toggle("is-active", active && a.hash === `#${active.id}`));
  };
  addEventListener("scroll", update, { passive: true });
  update();
}

// Search: Douze's MiniSearch UI, loaded on first use.

const dialog = document.querySelector("[data-search-dialog]");
let searchLoaded = false;

async function openSearch() {
  if (!dialog) return;
  setNavOpen(false);
  if (!searchLoaded) {
    searchLoaded = true;
    const base = document.querySelector("[data-search-ui]").dataset.base;
    const css = document.createElement("link");
    css.rel = "stylesheet";
    css.href = `${base}search/search.css`;
    document.head.append(css);
    await new Promise((resolve, reject) => {
      const script = document.createElement("script");
      script.src = `${base}search/search.js`;
      script.onload = resolve;
      script.onerror = reject;
      document.head.append(script);
    }).then(() => {
      new DouzeSearchUI({
        element: "#search",
        base: `${base}search/`,
        placeholder: "Search the documentation",
        showSubResults: true,
        onSelect: () => dialog.close(),
      });
    }).catch(() => {
      document.querySelector("#search").textContent = "Search is available once the site is built with its search step.";
    });
  }
  dialog.showModal();
  setTimeout(() => dialog.querySelector("input")?.focus(), 30);
}

document.querySelector("[data-search-open]")?.addEventListener("click", openSearch);
dialog?.addEventListener("click", (event) => { if (event.target === dialog) dialog.close(); });
document.addEventListener("keydown", (event) => {
  if (event.key === "Escape" && document.body.classList.contains("nav-open")) {
    setNavOpen(false);
    menu?.focus();
    return;
  }
  const typing = event.target.closest?.("input, textarea, [contenteditable]");
  if (!typing && (event.key === "/" || (event.key === "k" && (event.metaKey || event.ctrlKey)))) {
    event.preventDefault();
    openSearch();
  }
});
