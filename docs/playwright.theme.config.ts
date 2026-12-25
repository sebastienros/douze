import { defineConfig, devices } from "@playwright/test";

// Tests the documentation theme (site.theme: docs) on three sites, which Douze builds first (README.md): the site of
// `douze new docs tests/theme/_starter`, tests/theme/site, with locales and a base path, and tests/theme/versions.

export default defineConfig({
  testDir: "tests/theme",
  testMatch: "*.spec.ts",
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 1 : 0,
  reporter: process.env.CI ? [["list"], ["github"]] : "list",
  use: { trace: "retain-on-failure" },
  projects: [
    { name: "desktop", use: { ...devices["Desktop Chrome"], viewport: { width: 1440, height: 900 } } },
    { name: "mobile", use: { ...devices["Pixel 7"] } }
  ],
  webServer: [
    { command: "node scripts/serve.mjs tests/theme/_starter/_site 4174", url: "http://localhost:4174/", reuseExistingServer: !process.env.CI },
    { command: "node scripts/serve.mjs tests/theme/site/_site 4175 /project", url: "http://localhost:4175/project/", reuseExistingServer: !process.env.CI },
    { command: "node scripts/serve.mjs tests/theme/versions/_site 4176", url: "http://localhost:4176/", reuseExistingServer: !process.env.CI }
  ]
});
