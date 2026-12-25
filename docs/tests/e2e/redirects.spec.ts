import { expect, test } from "@playwright/test";

// The stubs that the redirects step writes for docs/_data/redirects.yml.

test("an old address keeps its query and fragment, and leaves no history entry", async ({ page }) => {
  await page.goto("/douze/");
  const entries = await page.evaluate(() => history.length);
  await page.goto("/douze/cli/?q=1#options");
  await expect(page).toHaveURL("/douze/reference/cli/?q=1#options");
  await expect(page.locator("h1")).toBeVisible();
  expect(await page.evaluate(() => history.length)).toBe(entries + 1);

  await page.goBack();
  await expect(page).toHaveURL("/douze/");
});

test("a page under a redirected folder leads to the same page under the new one", async ({ page }) => {
  await page.goto("/douze/steps/write/");
  await expect(page).toHaveURL("/douze/reference/steps/write/");
});

test("a fragment with a target of its own leads to it, the others follow the address", async ({ page }) => {
  await page.goto("/douze/images/?q=1#options");
  await expect(page).toHaveURL("/douze/reference/steps/images/?q=1#options");
  await page.goto("/douze/images/#social");
  await expect(page).toHaveURL("/douze/guide/social-images/");
  await page.goto("/douze/images/#other");
  await expect(page).toHaveURL("/douze/guide/images/#other");
  await page.goto("/douze/images/");
  await expect(page).toHaveURL("/douze/guide/images/");
});

test.describe("without JavaScript", () => {
  test.use({ javaScriptEnabled: false });

  test("an old address refreshes to the new page", async ({ page }) => {
    // The refresh interrupts the navigation.
    await page.goto("/douze/install/").catch(() => {});
    await page.waitForURL("/douze/guide/install/");
    await expect(page.locator("h1")).toBeVisible();
  });
});

test("a stub is not indexed and names the new page", async ({ request }) => {
  const html = await (await request.get("/douze/install/")).text();
  expect(html).toContain('<meta name="robots" content="noindex">');
  expect(html).toContain('<link rel="canonical" href="https://sebastienros.github.io/douze/guide/install/">');
});
