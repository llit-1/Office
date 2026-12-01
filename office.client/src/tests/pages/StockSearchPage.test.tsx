import { configureStore } from "@reduxjs/toolkit";
import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { Provider } from "react-redux";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, expect, it, vi } from "vitest";
import StockSearchPage from "../../Pages/Stock/StockSearchPage";

const { api, notifications } = vi.hoisted(() => ({
  api: {
    getStockLookups: vi.fn(),
    searchStock: vi.fn(),
    writeOffStockObjects: vi.fn(),
    getStockObjectCard: vi.fn(),
    writeOffStockObject: vi.fn(),
    getStockErrorMessage: (_error: unknown, fallback: string) => fallback,
  },
  notifications: { show: vi.fn() },
}));

vi.mock("@toolpad/core", () => ({ useNotifications: () => notifications }));
vi.mock("../../Pages/Stock/stock.api", () => api);

const firstCode = "4EC".padStart(24, "0");
const secondCode = "503".padStart(24, "0");
const thirdCode = "504".padStart(24, "0");

const item = (code: string, lastComment: { text: string; user: string | null; dateTime: string | null } | null = null) => ({
  code,
  category: "Фискальные регистраторы",
  subCategory: "АТОЛ",
  name: "27Ф",
  holderName: null,
  locationName: "Кабинет №3.23а склад",
  inStorage: true,
  lastComment,
});

beforeEach(() => {
  sessionStorage.clear();
  vi.clearAllMocks();
  api.getStockLookups.mockResolvedValue({ locations: [], holders: [], categories: [] });
  api.searchStock.mockResolvedValue([{
    key: "group-0",
    category: "Фискальные регистраторы",
    subCategory: null,
    name: null,
    holderName: null,
    locationName: "Кабинет №3.23а склад",
    items: [
      item(firstCode, { text: "Камчатская 3, ИП", user: "petrov", dateTime: "2026-11-20T10:15:00" }),
      item(secondCode),
      item(thirdCode),
    ],
  }]);
  api.getStockObjectCard.mockReturnValue(new Promise(() => undefined));
});

function renderPage(roles: string[]) {
  const state = { userData: { roles, loaded: true, newNotifications: [], activeNotifications: [] } };
  const store = configureStore({ reducer: () => state, preloadedState: state });
  render(
    <Provider store={store}>
      <MemoryRouter>
        <StockSearchPage />
      </MemoryRouter>
    </Provider>,
  );
}

async function search(user: ReturnType<typeof userEvent.setup>) {
  await waitFor(() => expect(api.getStockLookups).toHaveBeenCalled());
  await user.click(screen.getByRole("button", { name: "Найти" }));
  await screen.findByText("Камчатская 3, ИП");
}

it("shows the last comment with its date and author", async () => {
  const user = userEvent.setup();
  renderPage(["Stock"]);

  await search(user);

  expect(screen.getByText("20.11.2026 10:15 · petrov")).toBeInTheDocument();
  // Объекты без комментария в последнем трансфере тоже в таблице, просто с пустой ячейкой.
  expect(screen.getByRole("button", { name: `Открыть карточку объекта ${secondCode}` })).toBeInTheDocument();
  expect(screen.queryByRole("checkbox")).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: /Списать выбранное/ })).not.toBeInTheDocument();
});

it("selects objects by row click and writes them off with a required reason", async () => {
  const user = userEvent.setup();
  api.writeOffStockObjects.mockResolvedValue({ writtenOff: [firstCode, thirdCode], failed: [] });
  renderPage(["StockAdmin"]);
  await search(user);

  await user.click(screen.getByText("Камчатская 3, ИП"));
  await user.click(screen.getByRole("checkbox", { name: `Выбрать объект 0000 0000 0000 0000 0000 0504` }));
  expect(screen.getByRole("checkbox", { name: "Выбрать группу «Фискальные регистраторы»" })).toHaveProperty("indeterminate", true);

  await user.click(screen.getByRole("button", { name: "Списать выбранное (2)" }));
  const dialog = await screen.findByRole("dialog");
  expect(within(dialog).getByText("Списание: 2 объекта")).toBeInTheDocument();

  await user.click(within(dialog).getByRole("button", { name: "Списать 2" }));
  expect(within(dialog).getByText("Укажите причину списания, хотя бы 2 символа.")).toBeInTheDocument();
  expect(api.writeOffStockObjects).not.toHaveBeenCalled();

  await user.type(within(dialog).getByLabelText("Причина списания *"), " Сломан ФН ");
  await user.click(within(dialog).getByRole("button", { name: "Списать 2" }));

  await waitFor(() => expect(api.writeOffStockObjects).toHaveBeenCalledWith([firstCode, thirdCode], "Сломан ФН"));
  await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
  expect(notifications.show).toHaveBeenCalledWith("Списано: 2 объекта", expect.anything());
  expect(api.searchStock).toHaveBeenCalledTimes(2);
});

it("keeps objects the warehouse refused in the dialog with the reason", async () => {
  const user = userEvent.setup();
  api.writeOffStockObjects.mockResolvedValue({
    writtenOff: [firstCode],
    failed: [{ code: secondCode, message: "объект уже списан" }],
  });
  renderPage(["StockAdmin"]);
  await search(user);

  await user.click(screen.getByRole("checkbox", { name: "Выбрать группу «Фискальные регистраторы»" }));
  await user.click(screen.getByRole("button", { name: "Списать выбранное (3)" }));
  const dialog = await screen.findByRole("dialog");
  await user.click(within(dialog).getByRole("button", { name: "Убрать 0000 0000 0000 0000 0000 0504 из списания" }));

  await user.type(within(dialog).getByLabelText("Причина списания *"), "Сломан ФН");
  await user.click(within(dialog).getByRole("button", { name: "Списать 2" }));

  expect(await within(dialog).findByText("объект уже списан")).toBeInTheDocument();
  expect(within(dialog).getByText("Списание: 1 объект")).toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Списать выбранное (1)" })).toBeInTheDocument();
});

it("opens the object card by its code without selecting the row", async () => {
  const user = userEvent.setup();
  renderPage(["StockAdmin"]);
  await search(user);

  await user.click(screen.getByRole("button", { name: `Открыть карточку объекта ${firstCode}` }));

  expect(screen.getByRole("checkbox", { name: "Выбрать объект 0000 0000 0000 0000 0000 04EC" })).not.toBeChecked();
  expect(screen.queryByRole("button", { name: /Списать выбранное/ })).not.toBeInTheDocument();
});
