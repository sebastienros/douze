import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Locator, type Page } from "@playwright/test";

const starter = "http://localhost:4174";
const site = "http://localhost:4175/project";
const versions = "http://localhost:4176";

const isMobile = (page: Page) => page.viewportSize()!.width < 960;
const currentSection = (page: Page) => page.locator(isMobile(page) ? ".outline-menu a[aria-current]" : ".outline a[aria-current]");
const background = (page: Page) => page.evaluate(() => getComputedStyle(document.body).backgroundColor);

async function overflow(page: Page) {
  return page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
}

async function openMenu(page: Page) {
  if (isMobile(page)) await page.locator(".menu-button").click();
}

// Every kind of page: home, short, long, nested, own sidebar, untranslated, from right to left, 404.
const pages: Record<string, string> = {
  "starter home": `${starter}/`,
  "starter page": `${starter}/guide/`,
  "starter text": `${starter}/reference/markdown/text/`,
  "starter code": `${starter}/reference/markdown/code/`,
  "starter 404": `${starter}/nowhere/`,
  home: `${site}/`,
  short: `${site}/guide/`,
  long: `${site}/guide/long/`,
  nested: `${site}/guide/deep/`,
  "own sidebar": `${site}/api/types/`,
  untranslated: `${site}/ar/guide/long/`,
  names: `${site}/guide/names/`,
  "type information": `${site}/guide/hovers/`,
  "right to left": `${site}/ar/guide/`,
  "404": `${site}/nowhere/`,
  "old version": `${versions}/2.1/setup/`,
  "home of an old version": `${versions}/2.1/`,
  "version in development": `${versions}/next/install/`,
  "version from right to left": `${versions}/ar/2.1/setup/`
};

for (const scheme of ["light", "dark"] as const) {
  test.describe(`accessibility, ${scheme}`, () => {
    test.use({ colorScheme: scheme });

    for (const [name, url] of Object.entries(pages)) {
      test(`${name} has no axe violation and does not scroll sideways`, async ({ page }) => {
        await page.goto(url);
        expect(await overflow(page)).toBeLessThanOrEqual(0);
        const { violations } = await new AxeBuilder({ page })
          .withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa", "best-practice"])
          .analyze();
        expect(violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(", ")}`)).toEqual([]);
      });
    }

    test("the search results and the menu have no axe violation", async ({ page }) => {
      await page.goto(`${site}/guide/deep/`);
      if (isMobile(page)) {
        await openMenu(page);
        expect((await new AxeBuilder({ page }).analyze()).violations.map((v) => v.id)).toEqual([]);
        await page.locator(".menu-button").click();
      }
      await page.locator("[data-search-open]").click();
      await page.locator(".search input").fill("pelicans");
      await expect(page.locator(".douze-search__title").first()).toBeVisible();
      const { violations } = await new AxeBuilder({ page }).include(".search").analyze();
      expect(violations.map((v) => `${v.id}: ${v.nodes.map((n) => n.target).join(", ")}`)).toEqual([]);
    });
  });
}

test("the home and 404 pages have no sidebar on a wide screen", async ({ page }) => {
  test.skip(isMobile(page), "desktop only");
  for (const url of [`${site}/`, `${site}/nowhere/`]) {
    await page.goto(url);
    await expect(page.locator(".sidebar")).toBeHidden();
    await expect(page.locator(".menu-button")).toBeHidden();
  }
});

test("no page logs an error", async ({ page }) => {
  const errors: string[] = [];
  page.on("console", (m) => { if (m.type() === "error") errors.push(m.text()); });
  page.on("pageerror", (e) => errors.push(e.message));
  for (const [name, url] of Object.entries(pages)) if (!name.includes("404")) await page.goto(url);
  expect(errors).toEqual([]);
});

test("pages load nothing from another host", async ({ page }) => {
  const hosts = new Set<string>();
  page.on("request", (r) => hosts.add(new URL(r.url()).host));
  await page.goto(`${site}/guide/long/`);
  await page.locator("[data-search-open]").click();
  await expect(page.locator(".search input")).toBeVisible();
  expect([...hosts]).toEqual(["localhost:4175"]);
});

test.describe("sidebar and links", () => {
  test("shows the page, and opens the closed groups around it", async ({ page }) => {
    await page.goto(`${site}/guide/deep/`);
    await openMenu(page);
    const active = page.locator(".sidebar").getByRole("navigation", { name: "Documentation" }).locator("[aria-current=page]");
    await expect(active).toHaveCount(1);
    await expect(active).toHaveText("Deep page");
    await expect(active).toBeInViewport();
  });

  test("a long sidebar shows the page", async ({ page }) => {
    await page.goto(`${site}/guide/names/`);
    await openMenu(page);
    await expect(page.locator(".sidebar [aria-current=page]").last()).toBeInViewport();
  });

  test("groups close and open, with the keyboard too", async ({ page }) => {
    await page.goto(`${site}/guide/`);
    await openMenu(page);
    const group = page.locator(".sidebar summary", { hasText: "Advanced" });
    const link = page.locator(".sidebar a", { hasText: "Overview" });
    await expect(link).toBeHidden();
    await group.focus();
    await page.keyboard.press("Enter");
    await expect(link).toBeVisible();
    await group.click();
    await expect(link).toBeHidden();
  });

  test("breadcrumbs, previous and next follow the sidebar across groups", async ({ page }) => {
    await page.goto(`${starter}/guide/look/`);
    await expect(page.locator(".breadcrumbs li")).toHaveText(["Guide", "Change the look"]);
    await expect(page.locator(".pager__prev")).toHaveAttribute("href", "/guide/pages/");
    await page.locator(".pager__next").click();
    await expect(page).toHaveURL(`${starter}/reference/configuration/`);
  });

  test("a folder can have its own sidebar", async ({ page }) => {
    await page.goto(`${site}/api/types/`);
    await openMenu(page);
    await expect(page.locator(".sidebar nav").last().locator("a")).toHaveText(["The API", "Types"]);
  });

  test("shows the edit link and the date of the update", async ({ page }) => {
    await page.goto(`${site}/guide/`);
    await expect(page.locator(".page-info a")).toHaveAttribute("href", "https://example.org/edit/_content/guide/index.md");
    await expect(page.locator(".page-info time")).toHaveAttribute("datetime", "2026-03-04");
    await page.goto(`${site}/fr/guide/long/`);
    await expect(page.locator(".page-info a")).toHaveAttribute("href", "https://example.org/edit/_content/guide/long.md");
    await expect(page.locator(".page-info time")).toHaveCount(0);
  });

  test("a site replaces one template and changes a variable", async ({ page }) => {
    await page.goto(`${site}/guide/`);
    await expect(page.locator("footer[data-replaced]")).toHaveText("The footer");
    await expect(page.locator(".header")).toBeVisible();
    expect(await page.locator(".aside, .page-info, .search").first().evaluate((e) => getComputedStyle(e).getPropertyValue("--radius"))).toBe("3px");
  });
});

test.describe("menu of small screens", () => {
  test.beforeEach(({ page }) => { test.skip(!isMobile(page), "mobile only"); });

  test("opens, takes the focus, closes with Escape and gives the focus back", async ({ page }) => {
    await page.goto(`${site}/guide/long/`);
    const button = page.locator(".menu-button");
    await expect(page.locator(".sidebar a").first()).toBeHidden();
    await button.focus();
    await page.keyboard.press("Enter");
    await expect(button).toHaveAttribute("aria-expanded", "true");
    expect(await page.evaluate(() => document.querySelector(".sidebar")!.contains(document.activeElement))).toBe(true);
    // The page behind the menu is out of reach.
    expect(await page.locator("main").evaluate((e) => (e as HTMLElement).inert)).toBe(true);
    await page.keyboard.press("Escape");
    await expect(button).toBeFocused();
    await expect(page.locator(".sidebar a").first()).toBeHidden();
    expect(await page.locator("main").evaluate((e) => (e as HTMLElement).inert)).toBe(false);
  });

  test("has the links of the header, on the home page too", async ({ page }) => {
    await page.goto(`${site}/`);
    await page.locator(".menu-button").click();
    await page.locator(".sidebar").getByRole("link", { name: "API" }).click();
    await expect(page).toHaveURL(`${site}/api/`);
  });

  test("has the sidebar on the home and 404 pages", async ({ page }) => {
    for (const url of [`${site}/`, `${site}/nowhere/`]) {
      await page.goto(url);
      await page.locator(".menu-button").click();
      await expect(page.locator(".sidebar").getByRole("link", { name: "A long page" })).toBeVisible();
    }
  });

  test("the outline is a menu above the text", async ({ page }) => {
    await page.goto(`${site}/guide/long/`);
    await page.locator(".outline-menu summary").click();
    await page.locator(".outline-menu").getByRole("link", { name: "Section 4" }).click();
    await expect(page).toHaveURL(/#section-4$/);
    await expect(page.locator("#section-4")).toBeInViewport();
    await expect(page.locator(".outline-menu nav")).toBeHidden();
    // The header does not cover the section.
    const [heading, header] = await Promise.all([page.locator("#section-4").boundingBox(), page.locator(".header").boundingBox()]);
    expect(heading!.y).toBeGreaterThanOrEqual(header!.height);
  });
});

test.describe("outline", () => {
  test("follows the scroll", async ({ page }) => {
    await page.goto(`${site}/guide/long/`);
    await expect(currentSection(page)).toHaveCount(0);
    for (const id of ["section-2", "part-of-3", "section-5"]) {
      await page.evaluate((id) => scrollTo(0, document.getElementById(id)!.getBoundingClientRect().top + scrollY - 80), id);
      await expect(currentSection(page)).toHaveAttribute("href", `#${id}`);
    }
    await page.evaluate(() => scrollTo(0, document.documentElement.scrollHeight));
    await expect(currentSection(page)).toHaveAttribute("href", "#last");
    await page.evaluate(() => scrollTo(0, 0));
    await expect(currentSection(page)).toHaveCount(0);
  });

  test("leaves out the headings that are not shown", async ({ page }) => {
    await page.goto(`${site}/guide/long/`);
    await page.evaluate(() => { document.getElementById("last")!.style.display = "none"; });
    await page.evaluate(() => scrollTo(0, document.getElementById("section-2")!.getBoundingClientRect().top + scrollY - 80));
    await expect(currentSection(page)).toHaveAttribute("href", "#section-2");
    await page.evaluate(() => scrollTo(0, 0));
    await expect(currentSection(page)).toHaveCount(0);
  });

  test("shows the target of a jump, even one that cannot reach the top", async ({ page }) => {
    await page.goto(`${site}/guide/long/#wide-blocks`);
    await expect(currentSection(page)).toHaveAttribute("href", "#wide-blocks");
    if (!isMobile(page)) {
      await page.locator(".outline").getByRole("link", { name: "Last" }).click();
      await expect(currentSection(page)).toHaveAttribute("href", "#last");
      await page.goBack();
      await expect(currentSection(page)).toHaveAttribute("href", "#wide-blocks");
    }
  });
});

test.describe("colors", () => {
  test("the image of the home page follows the colors", async ({ page }) => {
    const requests: string[] = [];
    page.on("request", (request) => requests.push(new URL(request.url()).pathname));
    const image = page.locator(".hero img:visible");

    await page.emulateMedia({ colorScheme: "light" });
    await page.goto(`${site}/`);
    await expect(image).toHaveCount(1);
    await expect(image).toHaveAttribute("src", "/project/assets/hero.svg");
    await expect.poll(() => image.evaluate((e: HTMLImageElement) => e.complete && e.naturalWidth > 0)).toBe(true);
    expect(requests).toContain("/project/assets/hero.svg");
    expect(requests).not.toContain("/project/assets/hero-dark.svg");

    // The button of the header, then the system.
    await page.locator(".theme-button").click();
    await expect(image).toHaveCount(1);
    await expect(image).toHaveAttribute("src", "/project/assets/hero-dark.svg");
    await expect.poll(() => image.evaluate((e: HTMLImageElement) => e.complete && e.naturalWidth > 0)).toBe(true);
    await page.locator(".theme-button").click();
    await expect(image).toHaveAttribute("src", "/project/assets/hero.svg");
    await page.emulateMedia({ colorScheme: "dark" });
    await expect(image).toHaveAttribute("src", "/project/assets/hero-dark.svg");
  });

  test("follow the system, without a choice", async ({ page }) => {
    await page.emulateMedia({ colorScheme: "light" });
    await page.goto(`${starter}/reference/markdown/code/`);
    const light = await background(page);
    const codeLight = await page.locator(".code pre").first().evaluate((e) => getComputedStyle(e).backgroundColor);
    await page.emulateMedia({ colorScheme: "dark" });
    expect(await background(page)).not.toBe(light);
    expect(await page.locator(".code pre").first().evaluate((e) => getComputedStyle(e).backgroundColor)).not.toBe(codeLight);
    await expect(page.locator(".theme-button")).toHaveAttribute("aria-pressed", "true");
  });

  test("the choice is remembered, applied before the first paint, and code matches", async ({ page }) => {
    await page.emulateMedia({ colorScheme: "light" });
    await page.goto(`${starter}/reference/markdown/code/`);
    const light = await background(page);
    await page.locator(".theme-button").click();
    const dark = await background(page);
    expect(dark).not.toBe(light);
    const code = await page.locator(".code pre").first().evaluate((e) => getComputedStyle(e).backgroundColor);
    expect(code).toBe("rgb(36, 41, 46)");

    // Without the script of the theme, only the one in the head can have set it.
    await page.route("**/theme.js", (route) => route.abort());
    await page.goto(`${starter}/guide/`);
    expect(await background(page)).toBe(dark);
    await page.unroute("**/theme.js");

    // Choosing the colors of the system again follows the system again.
    await page.goto(`${starter}/guide/`);
    await page.locator(".theme-button").click();
    expect(await page.evaluate(() => localStorage.getItem("douze-theme"))).toBeNull();
    await page.emulateMedia({ colorScheme: "dark" });
    expect(await background(page)).toBe(dark);
  });
});

test.describe("search", () => {
  test("opens with the keyboard, finds a page, and the arrows move to it", async ({ page }) => {
    await page.goto(`${site}/api/`);
    await page.keyboard.press("Control+k");
    const input = page.locator(".search input");
    await expect(input).toBeFocused();
    await page.keyboard.type("pelicans");
    const result = page.locator(".douze-search__title").first();
    await expect(result).toHaveText("The guide");
    await expect(page.locator(".douze-search__status")).toContainText("pelicans");
    await page.keyboard.press("ArrowDown");
    await expect(result).toBeFocused();
    await page.keyboard.press("ArrowUp");
    await expect(input).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(page).toHaveURL(`${site}/guide/`);
  });

  test("works in a page with headings named like its parts", async ({ page }) => {
    await page.goto(`${site}/guide/names/`);
    await page.keyboard.press("Control+k");
    await page.locator(".search input").fill("herons");
    await expect(page.locator(".douze-search__title").first()).toHaveText("Names");
    await page.keyboard.press("Escape");
    await expect(page.getByRole("heading", { name: /^Search/ })).toBeVisible();
    await page.goto(`${site}/guide/names/#content`);
    await expect(currentSection(page)).toHaveAttribute("href", "#content");
  });

  test("Escape closes it and gives the focus back", async ({ page }) => {
    await page.goto(`${starter}/guide/`);
    await page.locator("[data-search-open]").click();
    await expect(page.locator(".search input")).toBeFocused();
    await page.keyboard.press("Escape");
    await expect(page.locator(".search")).toBeHidden();
    await expect(page.locator("[data-search-open]")).toBeFocused();
  });

  test("each language has its own index and texts", async ({ page }) => {
    await page.goto(`${site}/fr/guide/`);
    await page.locator("[data-search-open]").click();
    await page.locator(".search input").fill("pélicans");
    const result = page.locator(".douze-search__title").first();
    await expect(result).toHaveText("Le guide");
    await expect(result).toHaveAttribute("href", "/project/fr/guide/");
    await expect(page.locator(".douze-search__clear")).toHaveText("Effacer");
  });
});

test.describe("languages", () => {
  test("the page is written from right to left, its code from left to right", async ({ page }) => {
    await page.goto(`${site}/ar/guide/`);
    await expect(page.locator("html")).toHaveAttribute("dir", "rtl");
    await expect(page.locator("html")).toHaveAttribute("lang", "ar");
    expect(await page.locator(".code").evaluate((e) => getComputedStyle(e).direction)).toBe("ltr");
    if (!isMobile(page)) {
      const [sidebar, main] = await Promise.all([page.locator(".sidebar").boundingBox(), page.locator("main").boundingBox()]);
      expect(sidebar!.x).toBeGreaterThan(main!.x);
    }
    await openMenu(page);
    await expect(page.locator(".sidebar a[aria-current=page]").last()).toHaveText("الدليل");
  });

  test("the menu of languages closes with Escape, or a click elsewhere", async ({ page }) => {
    await page.goto(`${site}/fr/guide/`);
    const list = page.locator(".languages ul");
    await page.locator(".languages summary").click();
    await expect(list).toBeVisible();
    await page.keyboard.press("Escape");
    await expect(list).toBeHidden();
    await expect(page.locator(".languages summary")).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(list).toBeVisible();
    await page.locator(".prose p").last().click();
    await expect(list).toBeHidden();
  });

  test("links stay in the language, and the switcher changes it", async ({ page }) => {
    await page.goto(`${site}/fr/guide/`);
    await expect(page.locator(".pager__next")).toHaveAttribute("href", "/project/fr/guide/long/");
    await expect(page.locator(".pager__next")).toContainText("Suivant");
    await page.locator(".languages summary").click();
    await page.getByRole("link", { name: "English" }).click();
    await expect(page).toHaveURL(`${site}/guide/`);
  });

  test("an untranslated page says so and keeps the language of its text", async ({ page }) => {
    await page.goto(`${site}/ar/guide/long/`);
    await expect(page.locator(".notice")).toBeVisible();
    await expect(page.locator(".prose")).toHaveAttribute("lang", "en");
    await expect(page.locator(".prose")).toHaveAttribute("dir", "ltr");
  });
});

test.describe("versions", () => {
  test("the picker opens the same page of another version, and closes with Escape", async ({ page }) => {
    await page.goto(`${versions}/2.1/setup/?q=1#on-linux`);
    const picker = page.locator(".version-picker");
    await picker.locator("summary").click();
    await expect(picker.locator("a")).toHaveText(["Development unreleased", "3.0 stable", "2.1 unmaintained"]);
    await expect(picker.locator("[aria-current]")).toHaveText("2.1 unmaintained");
    await page.keyboard.press("Escape");
    await expect(picker.locator("ul")).toBeHidden();
    await picker.locator("summary").click();
    // The menu is not cut by an edge of the window.
    const box = (await picker.locator("ul").boundingBox())!;
    expect(box.x).toBeGreaterThanOrEqual(0);
    expect(box.x + box.width).toBeLessThanOrEqual(page.viewportSize()!.width);
    await picker.getByRole("link", { name: "3.0" }).click();
    await expect(page).toHaveURL(`${versions}/3.0/install/?q=1#on-linux`);
    await expect(page.locator(".version-banner")).toHaveCount(0);
  });

  test("the header keeps its buttons and the version in a narrow window", async ({ page }) => {
    await page.setViewportSize({ width: 320, height: 640 });
    await page.goto(`${versions}/3.0/install/`);
    // The name is whole: the picker is as wide as it would be with all the space it wants.
    const picker = page.locator(".version-picker");
    const width = (await picker.boundingBox())!.width;
    const wanted = await picker.evaluate((e: HTMLElement) => {
      e.style.flex = "none";
      const width = e.getBoundingClientRect().width;
      e.style.flex = "";
      return width;
    });
    expect(width).toBeCloseTo(wanted, 1);
    for (const button of await page.locator(".header .icon-button:visible, .header .search-button").all()) {
      expect((await button.boundingBox())!.width).toBe(40);
    }
    await picker.locator("summary").click();
    const box = (await page.locator(".version-picker ul").boundingBox())!;
    expect(box.x).toBeGreaterThanOrEqual(0);
    expect(box.x + box.width).toBeLessThanOrEqual(320);
  });

  test("the banner leads to the current version", async ({ page }) => {
    await page.goto(`${versions}/2.1/setup/`);
    await page.locator(".version-banner a").click();
    await expect(page).toHaveURL(`${versions}/3.0/install/`);
  });

  test("the search finds the pages of the version", async ({ page }) => {
    for (const [url, title] of [["/2.1/setup/", "Setup"], ["/3.0/install/", "Install"], ["/", null]] as const) {
      await page.goto(versions + url);
      await page.locator("[data-search-open]").click();
      await page.locator(".search input").fill("pelicans");
      await expect(page.locator(".douze-search__status")).toContainText("pelicans");
      await expect(page.locator(".douze-search__title")).toHaveText(title ? [title] : []);
      if (title) await expect(page.locator(".douze-search__title")).toHaveAttribute("href", url);
    }
  });
});

test.describe("keyboard and focus", () => {
  test("the first stop skips to the content", async ({ page }) => {
    await page.goto(`${site}/guide/long/`);
    await page.keyboard.press("Tab");
    await expect(page.locator(".skip-link")).toBeFocused();
    await expect(page.locator(".skip-link")).toBeInViewport();
    await page.keyboard.press("Enter");
    await expect(page.locator("main")).toBeFocused();
  });

  test("every stop is visible, has an outline, and is not under the header", async ({ page }) => {
    await page.goto(`${site}/guide/long/`);
    const seen: string[] = [];
    for (let i = 0; i < 80; i++) {
      await page.keyboard.press("Tab");
      const stop = await page.evaluate(() => {
        const e = document.activeElement as HTMLElement;
        if (e === document.body) return null;
        const box = e.getBoundingClientRect();
        const style = getComputedStyle(e);
        const x = Math.min(Math.max(box.x + box.width / 2, 0), innerWidth - 1);
        const y = Math.min(Math.max(box.y + Math.min(box.height / 2, 40), 0), innerHeight - 1);
        const top = document.elementFromPoint(x, y);
        return {
          name: `${e.tagName}.${e.className} ${e.textContent!.trim().slice(0, 30)}`,
          outline: parseFloat(style.outlineWidth) >= 2 && style.outlineStyle !== "none",
          covered: !(top && (e.contains(top) || top.contains(e)))
        };
      });
      if (!stop) break;
      seen.push(stop.name);
      expect(stop.outline, stop.name).toBe(true);
      expect(stop.covered, stop.name).toBe(false);
    }
    expect(seen.length).toBeGreaterThan(20);
  });

  test("targets are at least 24 pixels, but for links in a sentence", async ({ page }) => {
    for (const url of [`${site}/guide/long/`, `${site}/guide/`, `${site}/`, `${versions}/2.1/setup/`]) {
      await page.goto(url);
      const small = await page.evaluate(() => [...document.querySelectorAll<HTMLElement>("a, button, summary, input:not([disabled])")]
        .filter((e) => e.checkVisibility({ visibilityProperty: true }) && !e.closest(".prose p, .version-banner") && !e.matches(".skip-link"))
        .map((e) => ({ e, box: e.getBoundingClientRect() }))
        .filter(({ box }) => box.width > 0 && (box.width < 24 || box.height < 23.9))
        .map(({ e, box }) => `${e.className} ${e.textContent!.trim()} ${box.width}x${box.height}`));
      expect(small, url).toEqual([]);
    }
  });

  test("nothing moves when less motion is asked for", async ({ page }) => {
    await page.emulateMedia({ reducedMotion: "reduce" });
    await page.goto(`${site}/guide/long/`);
    expect(await page.evaluate(() => document.getAnimations().length)).toBe(0);
    expect(await page.evaluate(() => getComputedStyle(document.documentElement).scrollBehavior)).toBe("auto");
  });

  test("text can be spaced and enlarged without a loss", async ({ page }) => {
    // WCAG 1.4.10 and 1.4.12: a 320 pixel wide window, which is 400% of 1280, and wider spaces.
    await page.setViewportSize({ width: 320, height: 640 });
    for (const url of [`${site}/`, `${site}/guide/long/`, `${site}/ar/guide/`, `${site}/nowhere/`, `${versions}/next/install/`]) {
      await page.goto(url);
      await page.addStyleTag({ content: "* { line-height: 1.5 !important; letter-spacing: .12em !important; word-spacing: .16em !important; }" });
      expect(await overflow(page), url).toBeLessThanOrEqual(0);
    }
  });
});

test.describe("without scripts", () => {
  test.use({ javaScriptEnabled: false });

  test("the sidebar and the text can be read", async ({ page }) => {
    await page.goto(`${site}/guide/deep/`);
    await expect(page.locator(".sidebar a", { hasText: "Deep page" })).toBeVisible();
    await expect(page.locator("main h1")).toBeVisible();
    await expect(page.locator(".theme-button")).toBeHidden();
  });
});

test("the scripts of a site keep their names", async ({ page }) => {
  const errors: string[] = [];
  page.on("pageerror", (e) => errors.push(e.message));
  await page.goto(`${site}/guide/`);
  expect(await page.evaluate(() => (window as any).own)).toBe("site site site");
  expect(errors).toEqual([]);
});

test.describe("type information of code", () => {
  // The points of a popup, inside its rounded corners, that the reader does not see: out of the window, cut off by the
  // code block, or under another element.
  const hiddenPoints = (popup: Locator) => popup.evaluate((e) => {
    const { left, right, top, bottom } = e.getBoundingClientRect();
    const middle = (left + right) / 2;
    return [[left + 6, top + 6], [middle, top + 6], [right - 6, top + 6], [left + 6, bottom - 6], [middle, bottom - 6], [right - 6, bottom - 6]]
      .filter(([x, y]) => !e.contains(document.elementFromPoint(x, y)))
      .map(([x, y]) => `${Math.round(x)},${Math.round(y)}`);
  });

  // The blocks of a popup whose text goes past their edge.
  const cutTexts = (popup: Locator) => popup.evaluate((e) => [e, ...e.querySelectorAll("*")]
    .filter((x) => getComputedStyle(x).display !== "inline" && x.scrollWidth > x.clientWidth)
    .map((x) => x.tagName));

  test.beforeEach(async ({ page }) => {
    if (isMobile(page)) await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(`${site}/guide/hovers/`);
    // Room to have each block at the top and at the bottom of the window.
    await page.addStyleTag({ content: ".prose { padding-block: 100vh; }" });
  });

  for (const block of ["center", "end"] as const) {
    test(`a popup is shown whole, its block at the ${block} of the window`, async ({ page }) => {
      const symbols = page.locator(".twoslash-hover");
      await expect(symbols).toHaveCount(3);
      for (const symbol of await symbols.all()) {
        const popup = symbol.locator(".twoslash-popup");
        await symbol.evaluate((e, block) => e.scrollIntoView({ block, inline: "end" }), block);
        await symbol.hover();
        await expect(popup).toBeVisible();
        expect(await hiddenPoints(popup), await popup.innerText()).toEqual([]);
        expect(await cutTexts(popup), await popup.innerText()).toEqual([]);
        expect(await overflow(page)).toBeLessThanOrEqual(0);
        // The pointer can go into it.
        await popup.hover();
        await expect(popup).toBeVisible();
        await page.mouse.move(0, 0);
        await expect(popup).toBeHidden();
      }
    });
  }

  for (const side of ["left", "right"] as const) {
    test(`a popup is shown whole, its symbol cut off on the ${side}`, async ({ page }) => {
      const symbol = page.locator(".twoslash-hover").last();
      await symbol.evaluate((e, side) => {
        e.scrollIntoView({ block: "center" });
        const [code, text] = [e.closest("pre")!, e.getBoundingClientRect()];
        code.scrollLeft += (text.left + text.right) / 2 - code.getBoundingClientRect()[side];
        (e as HTMLElement).focus({ preventScroll: true });
      }, side);
      const popup = symbol.locator(".twoslash-popup");
      await expect(popup).toBeVisible();
      expect(await hiddenPoints(popup)).toEqual([]);
    });
  }

  test("a popup is shown whole with the keyboard, one at a time", async ({ page }) => {
    const [first, second] = await page.locator(".twoslash-hover").all();
    await first.focus();
    await expect(first.locator(".twoslash-popup")).toBeVisible();
    expect(await hiddenPoints(first.locator(".twoslash-popup"))).toEqual([]);
    await page.keyboard.press("Tab");
    await expect(second).toBeFocused();
    await expect(first.locator(".twoslash-popup")).toBeHidden();
    await expect(second.locator(".twoslash-popup")).toBeVisible();
    expect(await hiddenPoints(second.locator(".twoslash-popup"))).toEqual([]);
  });
});

test("the copy button copies the code", async ({ page }) => {
  await page.addInitScript(() => {
    Object.defineProperty(navigator, "clipboard", { value: { writeText: async (text: string) => { (window as any).copied = text; } } });
  });
  await page.goto(`${starter}/guide/`);
  await page.locator(".code").first().hover();
  await page.locator(".code-copy").first().click();
  await expect(page.locator(".code-copy").first()).toHaveText("Copied");
  expect(await page.evaluate(() => (window as any).copied)).toBe("douze serve");

  // A second click does not leave the message there.
  await page.waitForTimeout(500);
  await page.locator(".code-copy").first().click();
  await expect(page.locator(".code-copy").first()).toHaveText("Copy", { timeout: 3000 });
});
