import { expect, test, type Page } from "@playwright/test";

const url = "/douze/guide/diagrams-and-math/";
const node = (page: Page) => page.locator(".diagram svg .node rect").first();
const fill = (page: Page) => node(page).evaluate((e) => getComputedStyle(e).fill);

test.describe("diagrams and math", () => {
  test("diagrams follow the system theme, and data-theme over it", async ({ page }) => {
    await page.emulateMedia({ colorScheme: "light" });
    await page.goto(url);
    const light = await fill(page);
    await page.emulateMedia({ colorScheme: "dark" });
    const dark = await fill(page);
    expect(dark).not.toBe(light);

    const set = (theme: string) => page.evaluate((x) => { document.documentElement.dataset.theme = x; }, theme);
    await set("light");
    expect(await fill(page)).toBe(light);
    await page.emulateMedia({ colorScheme: "light" });
    await set("dark");
    expect(await fill(page)).toBe(dark);
  });

  test("the theme switch changes diagrams without moving the page", async ({ page }) => {
    await page.goto(url);
    const before = await fill(page);
    const box = () => page.locator(".diagram").first().evaluate((e) => [e.clientWidth, e.clientHeight]);
    const size = await box();
    await page.locator("[data-theme-toggle]").first().click();
    expect(await fill(page)).not.toBe(before);
    expect(await box()).toEqual(size);
  });

  test("the page downloads only the stylesheet and the fonts of its formulas, from the site", async ({ page, baseURL }) => {
    const requests: string[] = [];
    page.on("request", (r) => requests.push(r.url()));
    await page.goto(url, { waitUntil: "networkidle" });

    // The theme of this site has its fonts on Google Fonts; nothing else is on another host.
    expect(requests.filter((x) => !x.startsWith(baseURL!) && !/^(data:|https:\/\/fonts\.(googleapis|gstatic)\.com\/)/.test(x))).toEqual([]);
    expect(requests.filter((x) => /mermaid|katex.*\.js/i.test(x))).toEqual([]);
    expect(requests.filter((x) => x.endsWith("/katex.css"))).toHaveLength(1);
    const fonts = requests.filter((x) => x.includes("/katex/") && x.endsWith(".woff2"));
    expect(fonts.length).toBeGreaterThan(0);
    expect(fonts.length).toBeLessThan(20);
  });

  test("a page without a formula downloads nothing of it", async ({ page }) => {
    const requests: string[] = [];
    page.on("request", (r) => requests.push(r.url()));
    await page.goto("/douze/guide/markdown/", { waitUntil: "networkidle" });
    expect(requests.filter((x) => x.includes("katex"))).toEqual([]);
  });

  test("diagrams do not move the page when it loads", async ({ page }) => {
    await page.addInitScript(() => {
      (window as any).__moved = [];
      new PerformanceObserver((list) => {
        for (const entry of list.getEntries() as any[]) {
          for (const source of entry.sources) (window as any).__moved.push(source.node?.closest?.(".diagram") ? "diagram" : "other");
        }
      }).observe({ type: "layout-shift", buffered: true });
    });
    await page.goto(url);
    const heights = () => page.locator(".diagram").evaluateAll((all) => all.map((e) => e.getBoundingClientRect().height));
    const first = await heights();
    await page.evaluate(() => scrollTo(0, document.body.scrollHeight));
    await page.waitForTimeout(300);
    expect(await heights()).toEqual(first);
    expect(await page.evaluate(() => (window as any).__moved)).not.toContain("diagram");
  });

  test("a wide diagram stays readable and scrolls in its own box", async ({ page }) => {
    await page.setViewportSize({ width: 360, height: 740 });
    await page.goto(url);
    const view = page.locator(".diagram > div").first();
    const sizes = await view.evaluate((e) => {
      const svg = e.querySelector("svg")!;
      return { client: e.clientWidth, scroll: e.scrollWidth, label: 14 * svg.getBoundingClientRect().width / svg.viewBox.baseVal.width };
    });
    expect(sizes.scroll).toBeGreaterThan(sizes.client);
    expect(sizes.label).toBeGreaterThanOrEqual(11.9);
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);

    await view.focus();
    await page.keyboard.press("ArrowRight");
    await expect.poll(() => view.evaluate((e) => e.scrollLeft)).toBeGreaterThan(0);
  });

  test("diagrams and formulas have accessible names", async ({ page }) => {
    await page.goto(url);
    await expect(page.getByRole("img", { name: "From commit to release" })).toHaveAccessibleDescription(/A commit runs the tests/);
    await expect(page.getByRole("img", { name: "A page request" })).toBeVisible();
    await expect(page.locator(".math math annotation").first()).toContainText("\\int_0^\\infty");
    await expect(page.locator(".math .katex-html").first()).toHaveAttribute("aria-hidden", "true");
    await expect(page.locator("main")).toContainText("So $5 and $10 are prices");
  });

  test("the icon styles of the site do not reach diagrams", async ({ page }) => {
    await page.goto(url);
    expect(await page.locator(".diagram svg .node text").first().evaluate((e) => getComputedStyle(e).stroke)).toBe("none");
  });

  test("the search finds the label of a diagram", async ({ request }) => {
    const index = await (await request.get("/douze/search/index.json")).json();
    expect(JSON.stringify(index)).toContain("B -->|pass| C[Release]");
  });
});

test.describe("without JavaScript", () => {
  test.use({ javaScriptEnabled: false });

  test("diagrams and formulas are there", async ({ page }) => {
    await page.goto(url);
    await expect(page.locator(".diagram svg")).toHaveCount(2);
    await expect(page.locator(".diagram svg").first()).toBeVisible();
    await expect(page.locator(".diagram svg").first()).toContainText("Commit");
    await expect(page.locator(".math .katex-html").first()).toBeVisible();
    await expect(page.locator("pre.mermaid").first()).toContainText("flowchart LR");
  });
});
