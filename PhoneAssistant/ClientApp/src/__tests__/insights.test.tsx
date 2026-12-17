import { expect, it } from "vitest";
import { groupGaps } from "../insights";

it("表記の異なる同じ質問を通話単位で集約する", () => {
  const rows = groupGaps([
    { id: "a", gaps: ["営業時間は？", "営業時間は?", "振込先"] },
    { id: "b", gaps: ["営業時間は"] },
  ]);
  expect(rows).toHaveLength(2);
  expect([...rows[0].ids]).toEqual(["a", "b"]);
});
