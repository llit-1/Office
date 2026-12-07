import { expect, it } from "vitest";
import { describeItemCategories, moveById, parseCompositionLine } from "../../Pages/StudyMenu/studyMenu.utils";

it.each([
  ["простой текст", [{ text: "простой текст", style: "plain" }]],
  ["**Основа:** мука", [{ text: "Основа:", style: "bold" }, { text: " мука", style: "plain" }]],
  ["В продаже ==целиком== и **половинки**", [
    { text: "В продаже ", style: "plain" },
    { text: "целиком", style: "accent" },
    { text: " и ", style: "plain" },
    { text: "половинки", style: "bold" },
  ]],
  ["незакрытый **жирный", [{ text: "незакрытый **жирный", style: "plain" }]],
  ["<b>тег</b> остаётся текстом", [{ text: "<b>тег</b> остаётся текстом", style: "plain" }]],
])("parses composition line %j", (line, expected) => {
  expect(parseCompositionLine(line)).toEqual(expected);
});

it("moves an entry one step and stays inside the list", () => {
  const list = [{ id: 1 }, { id: 2 }, { id: 3 }];

  expect(moveById(list, 2, -1).map((entry) => entry.id)).toEqual([2, 1, 3]);
  expect(moveById(list, 3, 1).map((entry) => entry.id)).toEqual([1, 2, 3]);
  expect(list.map((entry) => entry.id)).toEqual([1, 2, 3]);
});

it("names item categories without repeating a parent of a chosen subcategory", () => {
  const categories = [
    { id: 1, parentId: null, title: "Хлеб" },
    { id: 2, parentId: 1, title: "Ржаные" },
    { id: 3, parentId: null, title: "Особые" },
  ];

  expect(describeItemCategories(categories, [1, 2, 3])).toBe("Хлеб / Ржаные, Особые");
  expect(describeItemCategories(categories, [1])).toBe("Хлеб");
});
