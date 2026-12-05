import assert from "node:assert/strict";
import { createHmac } from "node:crypto";
import { chromium } from "playwright-core";

const root = process.env.PHONE_DEMO_SCREENSHOTS;
const origin = "http://127.0.0.1:" + process.env.PHONE_DEMO_APP_PORT;
const browser = await chromium.launch({
  executablePath: process.env.PHONE_DEMO_BROWSER || undefined,
  headless: true,
  args: ["--disable-dev-shm-usage"],
});
try {
  const page = await browser.newPage({
    viewport: { width: 1440, height: 900 },
    deviceScaleFactor: 1,
    locale: "ja-JP",
    timezoneId: "Asia/Tokyo",
  });
  const problems = [];
  page.on("pageerror", (error) => problems.push(error.message));

  async function screenshot(name) {
    await page.evaluate(() => document.fonts.ready);
    await page.screenshot({
      path: root + "/" + name + ".png",
      fullPage: true,
      animations: "disabled",
    });
    console.log("Captured " + name);
  }

  await page.goto(origin + "/#live");
  await page
    .getByRole("heading", { name: "ライブ監視", exact: true })
    .waitFor();
  await page.getByText("接続済み", { exact: true }).waitFor();
  await page.getByRole("button", { name: /815000000101/ }).click();
  await page.getByText("先月の請求書を再発行していただけますか？").waitFor();
  await page.getByRole("button", { name: /815000000102/ }).waitFor();
  await screenshot("live-monitor");

  await page.getByRole("link", { name: "受電履歴" }).click();
  await page.getByRole("heading", { name: "受電一覧" }).waitFor();
  const archived = page.getByRole("row", { name: /815000000104/ });
  await archived.waitFor();
  await screenshot("call-history");
  await archived.getByRole("button", { name: "開く" }).click();
  await page.getByRole("heading", { name: "録音・接続状況" }).waitFor();
  await page
    .getByText("電話の受付時間を教えてください。", { exact: true })
    .waitFor();
  await page.getByText("保存範囲と再生確認", { exact: true }).click();
  assert.equal(await page.locator("audio").count(), 1);
  const wavePath = await page.locator("audio").getAttribute("src");
  assert(wavePath);
  const wave = await page.request.get(origin + wavePath, {
    headers: { Range: "bytes=0-43" },
  });
  assert.equal(wave.status(), 206);
  assert.equal((await wave.body()).subarray(0, 4).toString(), "RIFF");
  assert.match(wave.headers()["content-range"], /^bytes 0-43\//);
  const media = page.locator("audio");
  await media.evaluate(async (element) => {
    const loaded = new Promise((resolve, reject) => {
      element.addEventListener("loadedmetadata", resolve, { once: true });
      element.addEventListener("error", reject, { once: true });
    });
    element.preload = "metadata";
    element.load();
    await loaded;
  });
  assert.equal(await media.evaluate((element) => element.duration), 6);
  await media.evaluate(async (element) => {
    element.muted = true;
    try {
      await element.play();
      await new Promise((resolve) =>
        element.addEventListener("timeupdate", resolve, { once: true }),
      );
      if (!(element.currentTime > 0)) {
        throw new Error("The recording did not advance");
      }
    } finally {
      element.pause();
      element.currentTime = 0;
      element.muted = false;
    }
  });
  await screenshot("call-detail");

  await page.getByRole("link", { name: "部署", exact: true }).click();
  await page.getByRole("heading", { name: "転送先の部署" }).waitFor();
  assert.equal(await page.getByRole("textbox", { name: "部署名" }).count(), 3);
  await screenshot("departments");

  await page.getByRole("link", { name: "設定", exact: true }).click();
  await page.getByRole("heading", { name: "営業時間と案内" }).waitFor();
  await page.getByRole("textbox", { name: "knowledge.csv" }).waitFor();
  await screenshot("configuration");

  const saved = await (await page.request.get(origin + "/api/settings")).json();
  const edit = page.getByRole("textbox", { name: "時間外の案内" });
  await edit.fill("画面確認用の案内です。");
  const putSettings = page.waitForResponse(
    (response) =>
      response.url().endsWith("/api/settings") &&
      response.request().method() === "PUT",
  );
  await page.getByRole("button", { name: "公開する", exact: true }).click();
  assert.equal((await putSettings).status(), 200);
  const updated = await (
    await page.request.get(origin + "/api/settings")
  ).json();
  assert.notEqual(updated.id, saved.id);
  assert.equal(updated.settings.closedMessage, "画面確認用の案内です。");
  const openAllDay = await page.request.put(origin + "/api/settings", {
    headers: { "X-Phone-Admin": "1" },
    data: {
      expected: updated.id,
      settings: {
        ...saved.settings,
        hours: {
          ...saved.settings.hours,
          days: [0, 1, 2, 3, 4, 5, 6],
          opens: "00:00:00",
          closes: "00:00:00",
        },
      },
    },
  });
  assert.equal(openAllDay.status(), 200);

  const callId = "CA00000000000000000000000000000099";
  async function twilio(path, form, signed) {
    const signature = createHmac(
      "sha1",
      "local-fixture-not-a-real-twilio-token",
    );
    signature.update("https://phone-fixture.example.test" + path);
    for (const key of Object.keys(form).sort())
      signature.update(key + form[key]);
    return page.request.post(origin + path, {
      form,
      headers: signed
        ? { "X-Twilio-Signature": signature.digest("base64") }
        : {},
    });
  }
  const form = {
    AccountSid: "AC00000000000000000000000000000001",
    CallSid: callId,
    From: "+815000000199",
    To: "+815000000100",
  };
  assert.equal((await twilio("/twilio/incoming", form, false)).status(), 401);
  const incoming = await twilio("/twilio/incoming", form, true);
  assert.equal(incoming.status(), 200);
  assert.match(await incoming.text(), /<Connect>\s*<Stream/);
  const finish = await twilio(
    "/twilio/status",
    { AccountSid: form.AccountSid, CallSid: callId, CallStatus: "completed" },
    true,
  );
  assert.equal(finish.status(), 204);
  const call = await (
    await page.request.get(origin + "/api/calls/" + callId)
  ).json();
  assert.equal(call.status, "completed");
  assert.deepEqual(problems, []);
  console.log(
    "Verified SSE, settings publication, signed mock Twilio webhooks, and WAV byte ranges via Azurite.",
  );
} finally {
  await browser.close();
}
