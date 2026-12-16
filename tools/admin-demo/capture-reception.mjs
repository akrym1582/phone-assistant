import { chromium } from "playwright-core";
import { mkdir } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { join } from "node:path";

const dist = fileURLToPath(
  new URL("../../PhoneAssistant/ClientApp/dist/", import.meta.url),
);
const output = process.env.PHONE_DEMO_SCREENSHOTS || ".artifacts/admin-demo";
await mkdir(output, { recursive: true });

const call = {
  id: "CA" + "1".repeat(32),
  from: "+815000000104",
  started: "2026-05-15T10:30:00+09:00",
  ended: "2026-05-15T10:31:42+09:00",
  status: "completed",
  personName: "受付 太郎",
  mailState: "accepted",
  analysisState: "done",
  risk: "低",
  summary: "山田様から見積書の納期についてお問い合わせ。午後に折り返しを希望。",
};
const fixtures = {
  "/api/identity": { name: "デモ管理者", canEdit: true },
  "/api/dashboard": Array.from({ length: 30 }, (_, i) => {
    const handled = [24, 9, 6, 34, 28, 42, 31][i % 7];
    const transferred = Math.floor(handled / 4);
    const closed = i % 5,
      blocked = i % 3;
    return {
      date: new Date(Date.UTC(2026, 3, 16 + i)).toISOString().slice(0, 10),
      total: handled + closed + blocked,
      handled,
      completed: handled - transferred - 1,
      transferred,
      closed,
      blocked,
      seconds: handled * 102,
    };
  }),
  "/api/calls": { total: 1, items: [call] },
  ["/api/calls/" + call.id]: {
    ...call,
    assessment: {
      summary: call.summary,
      caller: "山田様",
      callback: "本日午後、発信元の番号へ",
      risk: call.risk,
      reason: "見積書の納期に関する通常の問い合わせです。",
      advice: "納期を確認し、本日午後に折り返してください。",
    },
  },
  "/api/settings": {
    id: "demo",
    agentVersion: "v1",
    knowledgeVersion: "v1",
    settings: {
      promptsYaml: "instructions: 丁寧に用件を確認してください。",
      knowledgeCsv:
        "id,category,question,answer,keywords\n1,受付,営業時間は？,平日9時から17時です。,時間",
      hours: {
        days: [1, 2, 3, 4, 5],
        opens: "09:00:00",
        closes: "17:00:00",
        timeZone: "Asia/Tokyo",
      },
      departments: [],
      people: [],
      record: true,
      retentionDays: 30,
      segmentSeconds: 1,
      notice: "応対品質の向上のため録音します。",
      closedMessage: "営業時間内におかけ直しください。",
      allowedNumbers: [],
      blockedNumbers: ["+815000000101"],
      closures: [
        {
          start: "2026-08-13",
          end: "2026-08-16",
          message: "夏季休業中です。8月17日以降におかけ直しください。",
        },
      ],
    },
  },
};
const browser = await chromium.launch({
  executablePath: process.env.PHONE_DEMO_BROWSER,
});
try {
  const page = await browser.newPage({
    viewport: { width: 1440, height: 900 },
    locale: "ja-JP",
    timezoneId: "Asia/Tokyo",
  });
  page.on("pageerror", console.error);
  await page.route("**/*", (route) => {
    const url = new URL(route.request().url());
    if (url.origin !== "http://127.0.0.1") return route.abort();
    const path = url.pathname;
    if (fixtures[path]) return route.fulfill({ json: fixtures[path] });
    if (path === "/" || path.startsWith("/assets/"))
      return route.fulfill({
        path: join(dist, path === "/" ? "index.html" : path),
      });
    return route.abort();
  });
  for (const [hash, name, heading] of [
    ["dashboard", "dashboard", "日別の着信"],
    ["history", "summary-list", "受電一覧"],
    ["history/" + call.id, "ai-summary", "AI 通話要約"],
    ["settings", "reception", "着信許可・拒否"],
  ]) {
    if (name === "ai-summary")
      await page.getByRole("button", { name: "開く" }).click();
    else await page.goto("http://127.0.0.1/#" + hash);
    const target = page.getByRole("heading", { name: heading });
    await target.waitFor({ timeout: 5000 });
    if (hash.startsWith("history"))
      await page.getByText(call.summary).waitFor({ timeout: 5000 });
    if (hash === "settings")
      await target.evaluate((el) => el.closest("section").scrollIntoView());
    await page.evaluate(() => document.fonts.ready);
    await page.screenshot({
      path: join(output, name + ".png"),
      animations: "disabled",
    });
  }
} finally {
  await browser.close();
}
