import { configureStore } from "@reduxjs/toolkit";
import { render, screen } from "@testing-library/react";
import { Provider } from "react-redux";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, expect, it, vi } from "vitest";
import FactoryPerson from "../../Pages/FactoryPerson/FactoryPerson";
import userDataReducer from "../../Store/userDataSlice";
import * as api from "../../Services/api";

vi.mock("../../Services/api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../../Services/api")>()),
  get: vi.fn(),
}));

beforeEach(() => {
  localStorage.clear();
  vi.mocked(api.get).mockReset();
  vi.mocked(api.get).mockImplementation(async (url: string) =>
    url === "/PersonalityFactory/persons" ? [{ id: 1, surname: "Иванов", name: "Пётр" }] : [],
  );
});

function renderPage(roles: string[], path = "/FactoryPerson") {
  const store = configureStore({
    reducer: { userData: userDataReducer },
    preloadedState: { userData: { newNotifications: [], activeNotifications: [], roles, loaded: true } },
  });
  render(
    <Provider store={store}>
      <MemoryRouter initialEntries={[path]}>
        <FactoryPerson />
      </MemoryRouter>
    </Provider>,
  );
}

it("роль сотрудников и структуры не видит справочники и СКУД", async () => {
  renderPage(["FactoryPersonStaff"], "/FactoryPerson?tab=skud");

  expect(await screen.findByText("Иванов")).toBeInTheDocument();
  expect(screen.getByText("Сотрудники")).toBeInTheDocument();
  expect(screen.getByText("Структура")).toBeInTheDocument();
  expect(screen.queryByText("Справочники")).not.toBeInTheDocument();
  expect(screen.queryByText("СКУД")).not.toBeInTheDocument();
  // пресеты таблицы есть у каждого пользователя, сверяются только данные разделов
  const sectionRequests = vi.mocked(api.get).mock.calls.map(([url]) => url).filter((url) => url !== "/TablePresets");
  expect(sectionRequests).toEqual(["/PersonalityFactory/persons"]);
});

it("полная роль видит все вкладки", async () => {
  renderPage(["FactoryPerson"]);

  await screen.findByText("Иванов");
  expect(screen.getByText("Справочники")).toBeInTheDocument();
  expect(screen.getByText("СКУД")).toBeInTheDocument();
});
