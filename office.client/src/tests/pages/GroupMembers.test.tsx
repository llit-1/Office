import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { MemoryRouter } from "react-router-dom";
import { describe, expect, it } from "vitest";
import GroupMembers from "../../Pages/Users/GroupMembers";

const members = [
  { id: 19, fullName: "Абрамов Василий", position: "Системный администратор", active: true },
  { id: 677, fullName: "Сурмина Ева", position: "Управляющий пекарни", active: true },
  { id: 30, fullName: "Агеев Антон", position: null, active: false },
];

const renderMembers = (list = members) =>
  render(
    <MemoryRouter>
      <GroupMembers members={list} />
    </MemoryRouter>,
  );

describe("GroupMembers", () => {
  it("shows who has the group and leads to the user's card", () => {
    renderMembers();

    expect(screen.getByRole("heading", { name: "Участники · 2" })).toBeInTheDocument();
    const list = screen.getByRole("list", { name: "Участники группы" });
    expect(within(list).getByRole("link", { name: /Сурмина Ева/ })).toHaveAttribute("href", "/Users/Edit/677");
    expect(within(list).getByText("Управляющий пекарни")).toBeInTheDocument();
  });

  it("marks inactive accounts and keeps them after active ones", () => {
    renderMembers();

    const links = within(screen.getByRole("list", { name: "Участники группы" })).getAllByRole("link");
    expect(links.map((link) => link.textContent)).toEqual([
      expect.stringContaining("Абрамов Василий"),
      expect.stringContaining("Сурмина Ева"),
      expect.stringMatching(/Агеев Антон.*неактивен/),
    ]);
  });

  it("collapses a long list and filters it by name", async () => {
    const user = userEvent.setup();
    const many = Array.from({ length: 12 }, (_, index) => ({
      id: index + 1,
      fullName: `Сотрудник ${index + 1}`,
      position: null,
      active: true,
    }));
    renderMembers(many);

    expect(screen.queryByRole("list", { name: "Участники группы" })).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Показать участников" }));
    await user.type(screen.getByRole("textbox", { name: "Поиск участника" }), "сотрудник 12");

    expect(within(screen.getByRole("list", { name: "Участники группы" })).getAllByRole("link")).toHaveLength(1);
  });

  it("says when nobody has the group", () => {
    renderMembers([]);

    expect(screen.getByText("Группа никому не выдана")).toBeInTheDocument();
  });
});
