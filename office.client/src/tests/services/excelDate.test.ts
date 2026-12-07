import { describe, expect, it } from "vitest";
import { toExcelDate } from "../../Services/excelDate";

// Ошибка видна только вне UTC: портал работает по Москве.
process.env.TZ = "Europe/Moscow";

describe("toExcelDate", () => {
  it("keeps the wall-clock time the user sees", () => {
    // Excel хранит дату без зоны, а библиотека выгрузки считает её по UTC
    const date = toExcelDate(new Date(2026, 11, 3, 10, 15));

    expect(date.getTime()).toBe(Date.UTC(2026, 11, 3, 10, 15));
  });

  it("does not move a midnight date to the previous day", () => {
    expect(toExcelDate(new Date(2026, 11, 3)).getTime()).toBe(Date.UTC(2026, 11, 3));
  });
});
