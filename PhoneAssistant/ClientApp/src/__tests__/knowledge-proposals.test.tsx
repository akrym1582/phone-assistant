import "@testing-library/jest-dom/vitest";
import { useState } from "react";
import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { SWRConfig } from "swr";
import { afterEach, expect, it, vi } from "vitest";
import type { KnowledgeProposal, ReviewProposal } from "../api/@types";
import KnowledgePage from "../knowledge";

const csv =
  "category,id,question,answer,keywords,extra\n営業,hours,営業時間は？,17時まで,営業,残す\n営業,closed,閉店時間は？,17時,閉店,備考\n";
const sample: KnowledgeProposal = {
  id: "p1",
  version: 2,
  status: "新規",
  department: "営業",
  language: "日本語",
  kind: "修正",
  question: "営業時間は？",
  answer: "",
  existing: [
    {
      id: "hours",
      category: "営業",
      question: "営業時間は？",
      answer: "17時まで",
      keywords: "営業",
    },
  ],
  count: 3,
  total: 4,
  last: "2026-01-01T00:00:00Z",
  reasons: ["回答訂正"],
  urgent: true,
  evidence: [
    {
      callId: "NT1",
      publicationId: "v1",
      at: "2026-01-01T00:00:00Z",
      candidates: ["hours", "closed"],
      used: ["hours"],
      reason: "回答訂正",
    },
  ],
  before: {
    total: 4,
    unresolved: 3,
    unnecessaryTransfers: 2,
    misinformation: 1,
    humanRequired: 1,
  },
  after: {
    total: 0,
    unresolved: 0,
    unnecessaryTransfers: 0,
    misinformation: 0,
    humanRequired: 0,
  },
  targetId: "",
  scenarioYaml: "",
};

function open(item = sample, editable = true, enabled = true) {
  const loadProposals = vi.fn(async () => ({
    enabled,
    publicationId: "v2",
    items: [item],
  }));
  const reviewProposal = vi.fn(async (body: ReviewProposal) => ({
    ...item,
    status: body.status,
    version: 3,
  }));
  const publish = vi.fn();
  function Page() {
    const [draft, setDraft] = useState(csv);
    return (
      <KnowledgePage
        publicationId="v2"
        loadProposals={loadProposals}
        reviewProposal={reviewProposal}
        clearSource={() => {}}
        csv={draft}
        dirty={draft !== csv}
        editable={editable}
        saving={false}
        error=""
        onChange={setDraft}
        onPublish={async (e) => {
          e.preventDefault();
          publish(draft);
        }}
      />
    );
  }
  render(
    <SWRConfig value={{ provider: () => new Map(), revalidateOnFocus: false }}>
      <Page />
    </SWRConfig>,
  );
  const user = userEvent.setup();
  async function select() {
    await user.click(await screen.findByText("改善候補"));
    await user.click(
      screen.getByRole("button", {
        name: item.status === "公開済み" ? "効果を確認" : "審査する",
      }),
    );
  }
  return { user, select, publish, reviewProposal, loadProposals };
}

afterEach(cleanup);

it("閲覧者には候補の根拠を取得しない", () => {
  const { loadProposals } = open(sample, false);
  expect(loadProposals).not.toHaveBeenCalled();
  expect(screen.queryByText("改善候補")).toBeNull();
});

it("訂正の根拠を確認し、検索テストを通った下書きだけを明示的に公開する", async () => {
  const { user, select, publish, reviewProposal } = open();
  await select();
  await user.click(screen.getByText(/根拠の通話/));
  expect(screen.getByRole("link")).toHaveAttribute("href", "#history/NT1");
  expect(screen.getByText("検索候補 ID hours、closed")).toBeVisible();
  expect(screen.getByText("採用 ID hours")).toBeVisible();
  expect(screen.getByLabelText("回答")).toHaveValue("");
  await user.type(screen.getByLabelText("回答"), "18時まで");
  await user.click(screen.getByText("修正して下書きに反映"));
  expect(await screen.findByText(/検索テストに合格/)).toBeVisible();
  const draftCsv = csv.replace("17時まで", "18時まで");
  expect(reviewProposal).toHaveBeenCalledWith(
    expect.objectContaining({
      id: "p1",
      version: 2,
      status: "修正",
      publicationId: "v2",
      draftCsv,
      targetId: "hours",
      scenarioYaml: '- "営業時間は？"',
    }),
  );
  expect(publish).not.toHaveBeenCalled();
  await user.click(screen.getByRole("button", { name: "公開する" }));
  expect(publish).toHaveBeenCalledWith(draftCsv);
});

it.each(["保留", "却下"])(
  "回答が空でも%sでき、下書きに変更を加えない",
  async (status) => {
    const { user, select, publish, reviewProposal } = open();
    await select();
    await user.click(screen.getByText(status));
    expect(
      await screen.findByText("改善候補を" + status + "にしました。"),
    ).toBeVisible();
    expect(reviewProposal).toHaveBeenCalledWith(
      expect.objectContaining({ status, draftCsv: "" }),
    );
    expect(screen.getByRole("button", { name: "公開する" })).toBeDisabled();
    expect(publish).not.toHaveBeenCalled();
  },
);

it("競合が起きても入力を残し、下書きや公開版に反映しない", async () => {
  const { user, select, publish, reviewProposal } = open();
  reviewProposal.mockRejectedValueOnce({
    isAxiosError: true,
    response: { status: 409 },
  });
  await select();
  await user.type(screen.getByLabelText("回答"), "変更案");
  await user.click(screen.getByText("修正して下書きに反映"));
  expect(await screen.findByRole("alert")).toHaveTextContent(/変更されました/);
  expect(screen.getByLabelText("回答")).toHaveValue("変更案");
  await user.click(screen.getByText("一覧へ戻る"));
  expect(screen.getByRole("button", { name: "公開する" })).toBeDisabled();
  expect(publish).not.toHaveBeenCalled();
});

it("統合では削除対象を明示して下書きに反映する", async () => {
  const { user, select, reviewProposal } = open({
    ...sample,
    kind: "統合",
    answer: "18時まで",
    existing: [
      ...sample.existing,
      {
        id: "closed",
        category: "営業",
        question: "閉店時間は？",
        answer: "17時",
        keywords: "閉店",
      },
    ],
  });
  await select();
  await user.selectOptions(screen.getByLabelText("反映先"), "hours");
  const remove = screen.getByRole("checkbox");
  expect(remove).not.toBeChecked();
  await user.click(remove);
  await user.click(screen.getByText("採用して下書きに反映"));
  expect(reviewProposal.mock.calls[0][0].draftCsv).toBe(
    "category,id,question,answer,keywords,extra\n営業,hours,営業時間は？,18時まで,営業,残す\n",
  );
});

it("公開済みの候補は母数を明記し、通話がない期間の率は算出しない", async () => {
  const { select } = open({ ...sample, status: "公開済み" });
  await select();
  expect(screen.getByText("同じ用件の公開前後の比較")).toBeVisible();
  expect(screen.getByText("75%")).toBeVisible();
  expect(screen.getAllByText("—")).toHaveLength(2);
  expect(screen.queryByLabelText("回答")).toBeNull();
});

it("新規採用の模擬検索に失敗した場合は修正して再試行できる", async () => {
  const { user, select, reviewProposal, publish } = open({
    ...sample,
    kind: "新規",
    existing: [],
    question: "予約方法は？",
  });
  reviewProposal.mockRejectedValueOnce({
    isAxiosError: true,
    response: { status: 400, data: "対象外の発話です。" },
  });
  await select();
  await user.type(screen.getByLabelText("新規 ID"), "reserve");
  await user.type(screen.getByLabelText("回答"), "Web で予約できます。");
  await user.click(screen.getByText("採用して下書きに反映"));
  expect(await screen.findByRole("alert")).toHaveTextContent(
    "対象外の発話です。",
  );
  expect(screen.getByLabelText("回答")).toHaveValue("Web で予約できます。");
  await user.clear(screen.getByLabelText(/検索テスト/));
  await user.type(screen.getByLabelText(/検索テスト/), "- 予約方法");
  await user.click(screen.getByText("採用して下書きに反映"));
  expect(await screen.findByText(/検索テストに合格/)).toBeVisible();
  expect(reviewProposal.mock.calls[1][0]).toMatchObject({
    status: "採用",
    targetId: "reserve",
    scenarioYaml: "- 予約方法",
  });
  expect(screen.getByText("Web で予約できます。")).toBeVisible();
  expect(publish).not.toHaveBeenCalled();
});
