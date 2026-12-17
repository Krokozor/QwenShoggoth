import asyncio
from playwright.async_api import async_playwright

async def main():
    async with async_playwright() as p:
        browser = await p.chromium.launch()
        page = await browser.new_page(viewport={"width": 1600, "height": 1000})
        errors = []
        page.on("console", lambda m: errors.append(f"console.{m.type}: {m.text}") if m.type in ("error",) else None)
        page.on("pageerror", lambda e: errors.append(f"pageerror: {e}"))
        failed = []
        page.on("requestfailed", lambda r: failed.append(f"{r.url} -> {r.failure}"))
        resp = await page.goto("http://localhost:5080/", wait_until="networkidle", timeout=30000)
        print("status:", resp.status if resp else None)
        await page.wait_for_timeout(2000)
        await page.screenshot(path="reports/ui-review-localhost-5080.png", full_page=False)
        print("title:", await page.title())
        print("errors:", errors if errors else "none")
        print("failed_requests:", failed if failed else "none")
        await browser.close()

asyncio.run(main())
