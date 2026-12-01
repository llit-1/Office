import { configureStore } from "@reduxjs/toolkit";
import { render, screen } from "@testing-library/react";
import { Provider } from "react-redux";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import Sensors from "../../Pages/Sensors/Sensors";
import userDataReducer from "../../Store/userDataSlice";
import * as api from "../../Services/api";

vi.mock("@toolpad/core", () => {
  const notifications = { show: vi.fn(), close: vi.fn() };
  return { useNotifications: () => notifications };
});

vi.mock("../../Services/api", async (importOriginal) => ({
  ...(await importOriginal<typeof import("../../Services/api")>()),
  get: vi.fn(),
}));

beforeEach(() => {
  vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new Error("offline")));
  vi.mocked(api.get).mockImplementation(async (url: string) =>
    url === "/Sensors/rooms"
      ? [{ id: 1, name: "Витрина", ip: "10.0.0.1", temp: 5, actual: 1, state: "OK", hasAlertSettings: false }]
      : [],
  );
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.mocked(api.get).mockReset();
});

function renderSensors(roles: string[]) {
  const store = configureStore({
    reducer: { userData: userDataReducer },
    preloadedState: { userData: { newNotifications: [], activeNotifications: [], roles, loaded: true } },
  });
  render(<Provider store={store}><Sensors /></Provider>);
}

it("роль просмотра всех графиков видит датчик и график, но не настройки", async () => {
  renderSensors(["SensorsViewAll"]);

  await screen.findByText("Витрина");
  expect(screen.getByRole("button", { name: "Открыть график температуры" })).toBeEnabled();
  expect(screen.queryByRole("button", { name: "Открыть настройки правила" })).not.toBeInTheDocument();
  expect(screen.queryByLabelText("Правило для датчика не настроено")).not.toBeInTheDocument();
  expect(screen.queryByText("Правила")).not.toBeInTheDocument();
  expect(screen.queryByText("Чаты")).not.toBeInTheDocument();
  expect(screen.queryByText("Добавить датчик")).not.toBeInTheDocument();
  expect(vi.mocked(api.get).mock.calls.map(([url]) => url)).not.toContain("/Sensors/rules");
});

it("обычный просмотр по-прежнему видит правила", async () => {
  renderSensors(["SensorsView"]);

  await screen.findByText("Витрина");
  expect(screen.getByRole("button", { name: "Открыть настройки правила" })).toBeInTheDocument();
  expect(screen.getByText("Правила")).toBeInTheDocument();
});
