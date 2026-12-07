import { describe, expect, it, vi } from "vitest";
import { exportReportTable } from "../../Pages/Reports/reports.excel";

process.env.TZ = "Europe/Moscow";

const excel = vi.hoisted(() => {
  const toFile = vi.fn().mockResolvedValue(undefined);
  const writeXlsxFile = vi.fn<(...args: unknown[]) => { toFile: typeof toFile }>(() => ({ toFile }));
  return { toFile, writeXlsxFile };
});

vi.mock("write-excel-file/browser", () => ({ default: excel.writeXlsxFile }));

describe("exportReportTable", () => {
  it("writes the sale time as shown in the report, not shifted to UTC", async () => {
    await exportReportTable(
      {
        code: "sales",
        title: "Продажи",
        locationName: "Точка",
        from: "2026-12-01",
        to: "2026-12-03",
        columns: [{ key: "date", label: "Дата и время продажи", type: "datetime" }],
        rows: [{ date: "2026-12-03T10:15:00" }],
      },
      "Продажи",
    );

    const [sheet] = excel.writeXlsxFile.mock.calls[0] as [Array<Array<{ value: unknown }>>];
    const cell = sheet[1][0].value as Date;
    expect(cell.getTime()).toBe(Date.UTC(2026, 11, 3, 10, 15));
  });
});
