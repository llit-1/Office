import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, expect, it } from "vitest";
import GenericTable, { type Column } from "../../Components/GenericTable/GenericTable";

interface Row {
  id: number;
  name: string;
  job: string;
  secret: string;
}

const rows: Row[] = [
  { id: 1, name: "Иванов", job: "Повар", secret: "альфа" },
  { id: 2, name: "Петров", job: "Старший повар", secret: "бета" },
  { id: 3, name: "Сидоров", job: "Кассир", secret: "гамма" },
];

// Колонки создаются на каждый рендер, как на страницах с действиями в ячейках.
const createColumns = (): Column<Row>[] => [
  { label: "Имя", render: (row) => <span><b>{row.name}</b></span>, sortValue: (row) => row.name },
  { key: "job", label: "Должность" },
  { key: "secret", label: "Скрытое", defaultVisible: false },
];

function Harness() {
  const [text, setText] = useState("");
  return (
    <MemoryRouter>
      <GenericTable<Row>
        columns={createColumns()}
        data={rows}
        loading={false}
        addOption={false}
        tableStateKey="search-test"
        searchText={text}
        onSearchTextChange={setText}
        searchQuery={text}
      />
    </MemoryRouter>
  );
}

const names = () => Array.from(document.querySelectorAll("tbody tr td:first-child b")).map((cell) => cell.textContent);
const marks = () => Array.from(document.querySelectorAll("tbody mark")).map((mark) => mark.textContent);

beforeEach(() => {
  localStorage.clear();
  Object.defineProperty(window, "innerWidth", { configurable: true, writable: true, value: 1280 });
});

it("ищет по всем видимым столбцам и подсвечивает разметку первого", async () => {
  const user = userEvent.setup();
  render(<Harness />);
  const search = screen.getByPlaceholderText("Поиск...");

  await user.type(search, "повар");
  expect(names()).toEqual(["Иванов", "Петров"]);
  expect(marks()).toEqual(["Повар", "повар"]);

  await user.clear(search);
  await user.type(search, "иван пов");
  expect(names()).toEqual(["Иванов"]);
  expect(marks()).toEqual(["Иван", "Пов"]);

  await user.clear(search);
  await user.type(search, "гамма");
  expect(names()).toEqual([]);
});

it("крестик стирает поиск, возвращает все строки и оставляет фокус в поле", async () => {
  const user = userEvent.setup();
  render(<Harness />);
  const search = screen.getByRole("textbox", { name: "Поиск по таблице" });
  expect(screen.queryByRole("button", { name: "Очистить поиск" })).not.toBeInTheDocument();

  await user.type(search, "кассир");
  expect(names()).toEqual(["Сидоров"]);
  await user.click(screen.getByRole("button", { name: "Очистить поиск" }));

  expect(search).toHaveValue("");
  expect(search).toHaveFocus();
  expect(names()).toEqual(["Иванов", "Петров", "Сидоров"]);
  expect(screen.queryByRole("button", { name: "Очистить поиск" })).not.toBeInTheDocument();
});

it("ввод в поиске столбца сразу фильтрует таблицу, очистка снимает фильтр", async () => {
  const user = userEvent.setup();
  render(<Harness />);

  await user.click(screen.getByLabelText("Фильтр по столбцу Должность"));
  const search = screen.getByPlaceholderText("Поиск");
  await user.type(search, "повар");

  expect(names()).toEqual(["Иванов", "Петров"]);
  expect(screen.getByLabelText("Выделить все")).toBeChecked();

  await user.clear(search);
  expect(names()).toHaveLength(3);

  await user.type(search, "касс");
  await user.click(screen.getByRole("button", { name: "Сбросить" }));
  expect(names()).toHaveLength(3);
  expect(search).toHaveValue("");
});

it("общий поиск не сбрасывает фильтр столбца", async () => {
  const user = userEvent.setup();
  render(<Harness />);

  await user.click(screen.getByLabelText("Фильтр по столбцу Должность"));
  await user.type(screen.getByPlaceholderText("Поиск"), "повар");
  await user.click(screen.getByRole("button", { name: "Готово" }));
  await user.type(screen.getByPlaceholderText("Поиск..."), "ров");

  expect(names()).toEqual(["Петров"]);
});

it("после очистки общего поиска фильтр столбца охватывает все подходящие значения", async () => {
  const user = userEvent.setup();
  render(<Harness />);
  const tableSearch = screen.getByPlaceholderText("Поиск...");

  await user.type(tableSearch, "иван");
  await user.click(screen.getByLabelText("Фильтр по столбцу Должность"));
  await user.type(screen.getByPlaceholderText("Поиск"), "повар");
  expect(names()).toEqual(["Иванов"]);

  await user.clear(tableSearch);
  expect(names()).toEqual(["Иванов", "Петров"]);

  // меню столбца всё ещё открыто
  expect(screen.getByRole("checkbox", { name: /Старший повар/ })).toBeChecked();
});

it("снятая при общем поиске галка не прячет значения, которых тогда не было видно", async () => {
  const user = userEvent.setup();
  render(<Harness />);
  const tableSearch = screen.getByPlaceholderText("Поиск...");

  await user.type(tableSearch, "ров");
  await user.click(screen.getByLabelText("Фильтр по столбцу Должность"));
  await user.click(screen.getByRole("checkbox", { name: /Кассир/ }));
  await user.clear(tableSearch);

  expect(names()).toEqual(["Иванов", "Петров"]);
});
