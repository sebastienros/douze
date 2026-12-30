import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Locator, type Page } from "@playwright/test";
import { createServer, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";

// The tabs of Markdown (::::tabs): the pages of the site, and pages written here for what no page of the site has.

const install = "/douze/guide/install/"; // two groups of the same name; ".NET tool" is in the second one only
const guide = "/douze/guide/markdown/";  // a tab with the id on-windows
const windows = "Windows (PowerShell)";

const group = (page: Page, n = 0) => page.locator(".douze-tabs[data-ready]").nth(n);
const tab = (group: Locator, name: string) => group.getByRole("tab", { name, exact: true });
const selected = (group: Locator) => group.getByRole("tab", { selected: true });

type Tab = [label: string, content: string];

// The HTML that Douze writes for a group (Douze.Tests/Markdown/TabsTests.cs).
const tabs = (tabs: Tab[], name?: string) =>
  `<div class="douze-tabs"${name ? ` data-group="${name}"` : ""}>\n${tabs.map(([label, content]) =>
    `<div class="douze-tabs__panel">\n<div class="douze-tabs__label">${label}</div>\n${content}\n</div>\n`).join("")}</div>\n`;

const document = (body: string, attributes = "") => `<!doctype html><html lang="en"${attributes}><head><title>Tabs</title>
<meta name="viewport" content="width=device-width"></head><body>
<link rel="stylesheet" href="/douze/assets/tabs/tabs.css">
<script src="/douze/assets/tabs/tabs.js"></script>
${body}</body></html>`;

async function open(page: Page, body: string, { attributes = "", hash = "" } = {}) {
  await page.route("**/tabs-test/", (route) => route.fulfill({ contentType: "text/html; charset=utf-8", body: document(body, attributes) }));
  await page.goto(`/tabs-test/${hash}`);
}

test("choosing a tab switches every group that has it and is remembered on other pages", async ({ page }) => {
  await page.goto(install);
  await expect(selected(group(page, 0))).toHaveText("macOS and Linux");
  await tab(group(page, 0), windows).click();
  await expect(selected(group(page, 0))).toHaveText(windows);
  await expect(selected(group(page, 1))).toHaveText(windows);
  await expect(group(page, 1).getByRole("tabpanel")).toHaveCount(1);

  // A label that the first group does not have leaves it as it is.
  await tab(group(page, 1), ".NET tool").click();
  await expect(selected(group(page, 0))).toHaveText(windows);
  await expect(selected(group(page, 1))).toHaveText(".NET tool");

  // The groups of another page do not have the last choice either: they show the one before.
  await page.goto("/douze/tutorial/1-setup/");
  await expect(selected(group(page))).toHaveText(windows);
  await page.goto(install);
  await expect(selected(group(page, 0))).toHaveText(windows);
  await expect(selected(group(page, 1))).toHaveText(".NET tool");
});

test("groups of different names are independent", async ({ page }) => {
  const pair: Tab[] = [["A", "a"], ["B", "b"]];
  await open(page, tabs(pair) + tabs(pair, "Other") + tabs(pair));
  await tab(group(page, 0), "B").click();
  await expect(page.getByRole("tab", { selected: true })).toHaveText(["B", "A", "B"]);
  await page.reload();
  await expect(page.getByRole("tab", { selected: true })).toHaveText(["B", "A", "B"]);
});

test("the page does not jump when groups above change their height", async ({ page }) => {
  const pair: Tab[] = [["Short", "<p>x</p>"], ["Long", "<p>x</p>".repeat(30)]];
  await open(page, tabs(pair) + tabs(pair) + tabs(pair) + "<p>x</p>".repeat(60), { attributes: ' style="scroll-behavior: smooth"' });
  for (const name of ["Long", "Short"]) {
    const target = tab(group(page, 2), name);
    await target.scrollIntoViewIfNeeded();
    await page.waitForTimeout(500);
    const before = (await target.boundingBox())!.y;
    await target.click();
    await expect(target).toHaveAttribute("aria-selected", "true");
    await page.waitForTimeout(200);
    expect(Math.abs((await target.boundingBox())!.y - before)).toBeLessThan(2);
  }
});

test("follows the keyboard pattern of tabs", async ({ page }) => {
  await open(page, tabs([["A", "<a href='#'>a</a>"], ["B", "b"], ["C", "c"]], "Letters"));
  const list = page.getByRole("tablist", { name: "Letters" });
  await expect(list).toBeVisible();
  await page.keyboard.press("Tab");
  await expect(tab(group(page), "A")).toBeFocused();
  for (const [key, name] of [["ArrowRight", "B"], ["ArrowRight", "C"], ["ArrowRight", "A"], ["ArrowLeft", "C"], ["Home", "A"], ["End", "C"], ["Home", "A"]]) {
    await page.keyboard.press(key);
    await expect(tab(group(page), name)).toBeFocused();
    await expect(selected(group(page))).toHaveText(name);
    await expect(group(page).getByRole("tabpanel", { name, exact: true })).toBeVisible();
  }
  // One tab stop for the list, then the panel, then its content.
  await page.keyboard.press("Tab");
  await expect(page.getByRole("tabpanel", { name: "A" })).toBeFocused();
  await page.keyboard.press("Tab");
  await expect(page.getByRole("link", { name: "a" })).toBeFocused();
});

test("the arrow keys follow the direction of the text", async ({ page }) => {
  await open(page, tabs([["A", "a"], ["B", "b"], ["C", "c"]]), { attributes: ' dir="rtl"' });
  await expect(page.getByRole("tablist", { name: "A, B, C" })).toBeVisible();
  await tab(group(page), "A").focus();
  await page.keyboard.press("ArrowLeft");
  await expect(selected(group(page))).toHaveText("B");
});

test("a link to an anchor in a hidden tab opens it", async ({ page }) => {
  await page.goto(guide);
  const panel = page.locator("#on-windows");
  const list = page.locator(".douze-tabs", { has: panel });
  await expect(panel).toBeHidden();
  await page.getByRole("link", { name: "on Windows" }).click();
  await expect(panel).toBeInViewport();
  await expect(selected(list)).toHaveText(windows);

  // The same link again, once another tab is selected.
  await tab(list, "macOS and Linux").click();
  await page.getByRole("link", { name: "on Windows" }).click();
  await expect(panel).toBeInViewport();

  // From another page, over the remembered choice, which it does not change.
  await page.goto(install);
  await expect(selected(group(page))).toHaveText("macOS and Linux");
  await page.goto(`${guide}#on-windows`);
  await expect(panel).toBeInViewport();
  await page.goto(install);
  await expect(selected(group(page))).toHaveText("macOS and Linux");
});

test("an anchor in nested tabs opens all of them, and the address bar works too", async ({ page }) => {
  const space = "<p>x</p>".repeat(60);
  const inner = tabs([["C", "c"], ["D", '<h2 id="été">Deep</h2>']], "Inner");
  const body = space + tabs([["A", "a"], ["B", inner]]) + space;
  await open(page, body, { hash: "#%C3%A9t%C3%A9" });
  await expect(page.getByRole("heading", { name: "Deep" })).toBeInViewport();

  await open(page, body);
  await page.reload();
  await page.evaluate(() => { location.hash = ""; scrollTo(0, 0); });
  await tab(group(page), "A").click();
  await expect(page.getByRole("heading", { name: "Deep" })).toBeHidden();
  await page.evaluate(() => { location.hash = "#été"; });
  await expect(page.getByRole("heading", { name: "Deep" })).toBeInViewport();
  await page.evaluate(() => { location.hash = "#%"; }); // not a valid escape
  await expect(page.getByRole("heading", { name: "Deep" })).toBeVisible();
});

test("a choice in nested tabs does not hide them", async ({ page }) => {
  await open(page, tabs([["A", "a"], ["B", tabs([["C", "c"], ["A", "inner"]])]]));
  await tab(group(page), "B").click();
  const inner = group(page).locator(".douze-tabs");
  await tab(inner, "A").click();
  await expect(inner.getByText("inner")).toBeVisible();
});

test("works when the storage is unavailable or holds something else", async ({ page }) => {
  const errors: string[] = [];
  page.on("pageerror", (e) => errors.push(e.message));
  const pair: Tab[] = [["A", "a"], ["B", "b"]];

  await page.addInitScript(() => localStorage.setItem("douze-tabs:", '{"not": "a list"}'));
  await open(page, tabs(pair));
  await expect(selected(group(page))).toHaveText("A");

  await page.addInitScript(() => Object.defineProperty(window, "localStorage", { get() { throw new DOMException("denied", "SecurityError"); } }));
  await page.reload();
  await tab(group(page), "B").click();
  await expect(selected(group(page))).toHaveText("B");
  expect(errors).toEqual([]);
});

test("a page loads the script once, and one kept by the browser follows the last choice", async ({ page }) => {
  const pair: Tab[] = [["A", "a"], ["B", "b"]];
  await open(page, tabs(pair) + '<script src="/douze/assets/tabs/tabs.js"></script>' + tabs(pair));
  await expect(page.getByRole("tablist")).toHaveCount(2);
  await page.evaluate(() => {
    localStorage.setItem("douze-tabs:", '["B"]');
    dispatchEvent(new PageTransitionEvent("pageshow", { persisted: true }));
  });
  await expect(page.getByRole("tab", { selected: true })).toHaveText(["B", "B"]);
});

test("back on a page opened by a link to a tab, that tab is still open", async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem("douze-tabs:", '["A"]'));
  await open(page, tabs([["A", "a"], ["B", '<p id="there">b</p>']]), { hash: "#there" });
  await expect(selected(group(page))).toHaveText("B");
  await page.evaluate(() => dispatchEvent(new PageTransitionEvent("pageshow", { persisted: true })));
  await expect(selected(group(page))).toHaveText("B");
});

test("groups added to the page by a script become tabs", async ({ page }) => {
  const pair: Tab[] = [["A", "a"], ["B", "b"]];
  await open(page, tabs(pair) + "<main></main>");
  await page.waitForLoadState("load");
  await page.evaluate((html) => { document.querySelector("main")!.innerHTML = html; }, tabs(pair));
  await tab(group(page, 1), "B").click();
  await expect(page.getByRole("tab", { selected: true })).toHaveText(["B", "B"]);
});

test("fifty groups are ready with the page, without a shift of its layout", async ({ page }) => {
  const three: Tab[] = [["A", "<p>a</p>"], ["B", "<p>b</p>".repeat(3)], ["C", "<p>c</p>"]];
  await page.addInitScript(() => {
    localStorage.setItem("douze-tabs:", '["B"]');
    (window as any).shift = 0;
    new PerformanceObserver((list) => { for (const entry of list.getEntries()) (window as any).shift += (entry as any).value; })
      .observe({ type: "layout-shift", buffered: true });
  });
  await open(page, `${tabs(three)}<p>Text</p>`.repeat(50));
  await expect(page.getByRole("tab", { selected: true })).toHaveText(Array(50).fill("B"));
  await page.waitForTimeout(300);
  expect(await page.evaluate(() => (window as any).shift)).toBe(0);
});

test("never paints another tab while the page loads", async ({ page, baseURL }) => {
  const pair: Tab[] = [["A", "<p>a</p>"], ["B", "<p>b</p>"]];
  const html = document(tabs(pair) + "<p>between</p>" + tabs(pair));
  // The page arrives in pieces cut in the middle of the panels, slowly enough for the browser to paint each one.
  const send = async (response: ServerResponse) => {
    response.writeHead(200, { "content-type": "text/html" });
    const pieces = html.split(/(?<=<p>[ab]<\/p>)/);
    expect(pieces.length).toBeGreaterThan(4);
    for (const piece of pieces) {
      response.write(piece);
      await new Promise((resolve) => setTimeout(resolve, 120));
    }
    response.end();
  };
  const server = createServer(async (request, response) => {
    if (request.url === "/") return void send(response);
    const asset = await fetch(baseURL + request.url!);
    response.writeHead(asset.status, { "content-type": asset.headers.get("content-type")! });
    response.end(await asset.text());
  });
  await new Promise<void>((resolve) => server.listen(0, resolve));

  try {
    await page.addInitScript(() => {
      localStorage.setItem("douze-tabs:", '["B"]');
      const seen = new Set<string>();
      (window as any).seen = seen;
      const look = () => {
        for (const panel of document.querySelectorAll<HTMLElement>(".douze-tabs__panel")) {
          if (panel.getClientRects().length) seen.add(panel.innerText.trim());
        }
        requestAnimationFrame(look);
      };
      requestAnimationFrame(look);
    });
    await page.goto(`http://localhost:${(server.address() as AddressInfo).port}/`);
    await expect(selected(group(page, 1))).toHaveText("B");
    expect(await page.evaluate(() => [...(window as any).seen])).toEqual(["b"]);
  } finally {
    server.close();
  }
});

test("the code of a code group fills its tab, without another title", async ({ page }) => {
  await page.goto(guide);
  const list = page.locator(".douze-tabs--code");
  await expect(list.getByRole("tab")).toHaveText(["npm", "pnpm", "package.json"]);
  await tab(list, "package.json").click();
  const panel = list.getByRole("tabpanel");
  await expect(panel).toHaveCount(1);
  await expect(panel.locator("figcaption")).toHaveCount(0);
  const [outer, inner] = [(await panel.boundingBox())!, (await panel.locator("figure").boundingBox())!];
  expect(inner).toEqual(outer);
});

test("print shows every panel under its label", async ({ page }) => {
  await page.goto(install);
  await expect(group(page)).toBeVisible();
  await page.emulateMedia({ media: "print" });
  const first = group(page);
  await expect(first.getByRole("tablist")).toBeHidden();
  await expect(first.locator(".douze-tabs__label")).toHaveText(["macOS and Linux", windows]);
  for (const element of [...await first.locator(".douze-tabs__label").all(), ...await first.locator(".douze-tabs__panel").all()]) {
    await expect(element).toBeVisible();
  }
});

test("pages without tabs load nothing", async ({ page }) => {
  const requests: string[] = [];
  page.on("request", (request) => requests.push(request.url()));
  await page.goto("/douze/guide/collections/");
  expect(requests.filter((url) => url.includes("/tabs/"))).toEqual([]);
});

test.describe("without JavaScript", () => {
  test.use({ javaScriptEnabled: false });

  test("every panel shows under its label", async ({ page }) => {
    await page.goto(install);
    const first = page.locator(".douze-tabs").first();
    await expect(first.locator(".douze-tabs__label")).toHaveText(["macOS and Linux", windows]);
    await expect(first.locator(".douze-tabs__label").nth(1)).toBeVisible();
    await expect(first.locator(".douze-tabs__panel").nth(0)).toBeVisible();
    await expect(first.locator(".douze-tabs__panel").nth(1)).toBeVisible();
    await expect(page.getByRole("tab")).toHaveCount(0);
  });
});

for (const colorScheme of ["light", "dark"] as const) {
  test(`has no accessibility violation (${colorScheme})`, async ({ page }) => {
    await page.emulateMedia({ colorScheme });
    await page.goto(guide);
    await expect(group(page)).toBeVisible();
    // Code blocks that scroll are not the tabs': the highlight step writes them the same everywhere.
    expect((await new AxeBuilder({ page }).include(".douze-tabs").exclude("pre").analyze()).violations).toEqual([]);

    // The default styles, on a page without any other.
    await open(page, `<main><h1>Tabs</h1>${tabs([["A", "<p>a</p>"], ["B", "<p>b</p>"]])}</main>`,
      { attributes: ` style="color-scheme: ${colorScheme}"` });
    await expect(group(page)).toBeVisible();
    expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);
  });
}
