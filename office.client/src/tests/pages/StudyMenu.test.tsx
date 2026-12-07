import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { configureStore } from "@reduxjs/toolkit";
import { Suspense } from "react";
import { Provider } from "react-redux";
import { MemoryRouter, Routes } from "react-router-dom";
import { beforeAll, beforeEach, expect, it, vi } from "vitest";
import { anonymousRoutes, isAnonymousPath, preloadRouteForPath, renderConfiguredRoute } from "../../App/routes";
import StudyMenuEditor from "../../Pages/StudyMenu/StudyMenuEditor";
import backButton from "../../Store/stateForBackButtonSlice";
import pageTitle from "../../Store/stateForPageTitleSlice";

const api = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn(), put: vi.fn(), del: vi.fn() }));

vi.mock("../../Services/api", () => ({
  get: api.get,
  post: api.post,
  put: api.put,
  del: api.del,
  getApiBaseUrl: () => "/api",
  getFriendlyErrorMessage: (_error: unknown, fallback: string) => fallback,
}));

function bread(id: number, title: string, composition: string, extra: Partial<{ mark: string; categoryIds: number[] }> = {}) {
  return {
    id,
    title,
    composition,
    mark: extra.mark ?? "",
    characteristics: [] as { title: string; value: string }[],
    categoryIds: extra.categoryIds ?? [1],
    isHidden: false,
    imageVersion: `v${id}`,
  };
}

const menu = {
  categories: [
    { id: 1, parentId: null, title: "Хлеб" },
    { id: 2, parentId: 1, title: "Ржаные" },
    { id: 3, parentId: null, title: "Напитки" },
  ],
  items: [
    {
      ...bread(10, "Бородинский", "**Основа:** мука ржаная, солод.\n**Корочка:** обсыпана кориандром.\n\n==В продаже целиком==", { mark: "Без дрожжей", categoryIds: [1, 2] }),
      characteristics: [{ title: "Мука", value: "Ржаная" }],
    },
    bread(11, "Батон нарезной", "**Основа:** мука пшеничная высшего сорта.\n**Мякиш:** эластичный, сладковатый."),
    bread(13, "Чиабатта", "**Основа:** мука пшеничная, оливковое масло.\n**Мякиш:** крупные поры, влажный."),
    bread(14, "Фокачча", "**Основа:** мука пшеничная, прованские травы.\n**Корочка:** золотистая, с маслом."),
    bread(15, "Булка Хала", "**Основа:** мука пшеничная, яйцо.\n**Украшение:** мак, плетёная форма."),
    { ...bread(12, "Морс", "**Основа:** клюква, вода, сахар без консервантов.", { categoryIds: [3] }), imageVersion: null },
  ],
};

// Страница маршрута грузится лениво: на холодном запуске импорт дольше, чем ждёт findBy.
beforeAll(async () => {
  await preloadRouteForPath("/study-menu");
});

beforeEach(() => {
  api.get.mockReset();
  api.post.mockReset();
  api.put.mockReset();
  api.del.mockReset();
  window.localStorage.clear();
});

function renderPublicMenu(path = "/study-menu") {
  render(
    <MemoryRouter initialEntries={[path]}>
      <Routes>
        {anonymousRoutes.map((route) => renderConfiguredRoute(route, (element) => <Suspense fallback={null}>{element}</Suspense>))}
      </Routes>
    </MemoryRouter>,
  );
}

function cardTitles(listName: string | RegExp) {
  return within(screen.getByRole("list", { name: listName })).getAllByRole("listitem").map((card) => within(card).getByRole("button").querySelector("span + span > span")?.textContent);
}

it("opens the QR address without login and without the portal session", () => {
  expect(isAnonymousPath("/study-menu")).toBe(true);
  expect(isAnonymousPath("/StudyMenu")).toBe(false);
  expect(isAnonymousPath("/Login")).toBe(false);
});

it("reference shows the catalog by sections and finds items by category, ingredient and mark", async () => {
  api.get.mockResolvedValue(menu);
  const user = userEvent.setup();

  renderPublicMenu();

  expect(await screen.findByRole("heading", { name: "Хлеб 5" })).toBeInTheDocument();
  expect(screen.getByRole("heading", { name: "Учебное меню" })).toBeInTheDocument();
  expect(api.get).toHaveBeenCalledWith("/StudyMenu/menu", { skipAuthRefresh: true, skipAuthRedirect: true });
  expect(cardTitles("Напитки")).toEqual(["Морс"]);
  expect(screen.getByText("Основа: мука ржаная, солод. · Корочка: обсыпана кориандром.")).toBeInTheDocument();
  expect(screen.getByText("Без дрожжей")).toBeInTheDocument();

  await user.click(screen.getByRole("tab", { name: "Хлеб" }));
  await user.click(screen.getByRole("tab", { name: "Ржаные" }));
  expect(cardTitles("Позиции")).toEqual(["Бородинский"]);

  const search = screen.getByRole("searchbox", { name: "Поиск по меню" });
  await user.type(search, "кориандр");
  expect(screen.queryByRole("tablist", { name: "Категории" })).not.toBeInTheDocument();
  expect(cardTitles("Найдено: 1")).toEqual(["Бородинский"]);

  await user.clear(search);
  await user.type(search, "дрожж");
  expect(cardTitles("Найдено: 1")).toEqual(["Бородинский"]);
});

it("reference opens an item card with formatted composition", async () => {
  api.get.mockResolvedValue(menu);
  const user = userEvent.setup();

  renderPublicMenu();
  const card = await screen.findByRole("button", { name: /^Бородинский/ });
  expect(card.querySelector("img")).toHaveAttribute("src", "/api/StudyMenu/items/10/image?v=v10&size=thumb");
  await user.click(card);

  const dialog = screen.getByRole("dialog", { name: "Бородинский" });
  expect(within(dialog).getByText(/^Основа:/).tagName).toBe("STRONG");
  expect(within(dialog).getByText("В продаже целиком").tagName).toBe("STRONG");
  expect(within(dialog).queryByText(/\*\*|==/)).not.toBeInTheDocument();
  expect(within(dialog).getByText("Ржаная")).toBeInTheDocument();
  expect(within(dialog).getByRole("img", { name: "Бородинский" })).toHaveAttribute("src", "/api/StudyMenu/items/10/image?v=v10");
});

it("explains a failed load and retries", async () => {
  api.get.mockRejectedValueOnce(new Error("offline")).mockResolvedValueOnce(menu);
  const user = userEvent.setup();

  renderPublicMenu();
  await user.click(await screen.findByRole("button", { name: "Повторить" }));

  expect(await screen.findByText("Морс")).toBeInTheDocument();
});

it("editor creates an item with chosen categories", async () => {
  api.get.mockResolvedValue({ ...menu, items: [] });
  api.post.mockImplementation(async (_url: string, body: { title: string; categoryIds: number[] }) => ({
    id: 50,
    title: body.title,
    composition: "",
    mark: "",
    characteristics: [],
    categoryIds: body.categoryIds,
    isHidden: false,
    imageVersion: null,
  }));
  const user = userEvent.setup();
  const store = configureStore({ reducer: { pageTitle, backButton } });

  render(
    <Provider store={store}>
      <MemoryRouter>
        <StudyMenuEditor />
      </MemoryRouter>
    </Provider>,
  );

  await user.click(await screen.findByRole("button", { name: "Позиция" }));
  const dialog = screen.getByRole("dialog", { name: "Новая позиция" });
  await user.type(within(dialog).getByLabelText("Название"), "Чиабатта");
  await user.click(within(dialog).getByRole("checkbox", { name: "Ржаные" }));
  await user.click(within(dialog).getByRole("button", { name: "Сохранить" }));

  expect(api.post).toHaveBeenCalledWith("/StudyMenu/items", expect.objectContaining({ title: "Чиабатта", categoryIds: [2], isHidden: false }));
  expect(await screen.findByText("Хлеб / Ржаные")).toBeInTheDocument();
  expect(screen.queryByRole("dialog", { name: "Новая позиция" })).not.toBeInTheDocument();
});

function renderEditor() {
  const store = configureStore({ reducer: { pageTitle, backButton } });
  render(
    <Provider store={store}>
      <MemoryRouter>
        <StudyMenuEditor />
      </MemoryRouter>
    </Provider>,
  );
}

it("editor deletes an item from its card after confirmation", async () => {
  api.get.mockResolvedValue(menu);
  api.del.mockResolvedValue(undefined);
  const user = userEvent.setup();

  renderEditor();

  await user.click(await screen.findByRole("button", { name: /^Морс/ }));
  await user.click(within(screen.getByRole("dialog", { name: "Позиция меню" })).getByRole("button", { name: "Удалить" }));
  await user.click(within(screen.getByRole("dialog", { name: "Удалить позицию?" })).getByRole("button", { name: "Удалить" }));

  expect(api.del).toHaveBeenCalledWith("/StudyMenu/items/12");
  expect(screen.queryByRole("button", { name: /^Морс/ })).not.toBeInTheDocument();
});

it("editor hides an item from the menu with the visibility switch", async () => {
  api.get.mockResolvedValue(menu);
  api.put.mockImplementation(async (_url: string, body: { isHidden: boolean }) => ({ ...menu.items[5], ...body }));
  const user = userEvent.setup();

  renderEditor();

  await user.click(await screen.findByRole("button", { name: /^Морс/ }));
  const dialog = screen.getByRole("dialog", { name: "Позиция меню" });
  fireEvent.click(within(dialog).getByRole("checkbox", { name: "Показывать в меню" }));
  await user.click(within(dialog).getByRole("button", { name: "Сохранить" }));

  expect(api.put).toHaveBeenCalledWith("/StudyMenu/items/12", expect.objectContaining({ isHidden: true }));
  expect(await screen.findByText("Скрыта")).toBeInTheDocument();
});

it("editor loads the photo of a hidden item with its token instead of a public link", async () => {
  const hidden = { ...bread(16, "Черновик", "**Основа:** тесто"), isHidden: true, hasThumbnail: true };
  api.get.mockImplementation(async (url: string) => (url.includes("/image") ? new Blob(["photo"]) : { ...menu, items: [...menu.items, hidden] }));
  // В jsdom нет URL.createObjectURL: подставляем на время теста.
  vi.stubGlobal("URL", Object.assign(URL, { createObjectURL: vi.fn(() => "blob:hidden-photo"), revokeObjectURL: vi.fn() }));

  renderEditor();

  const card = await screen.findByRole("button", { name: /^Черновик/ });
  await waitFor(() => expect(card.querySelector("img")).toHaveAttribute("src", "blob:hidden-photo"));
  expect(api.get).toHaveBeenCalledWith("/StudyMenu/items/16/image?v=v16&size=thumb", { responseType: "blob", skipAuthRedirect: true });
  expect(screen.getByRole("button", { name: /^Морс/ }).querySelector("img")).toBeNull();
  expect(screen.getByRole("button", { name: /^Батон нарезной/ }).querySelector("img")).toHaveAttribute("src", "/api/StudyMenu/items/11/image?v=v11&size=thumb");

  vi.unstubAllGlobals();
});

it("editor moves an item within the catalog order", async () => {
  api.get.mockResolvedValue(menu);
  api.put.mockResolvedValue(undefined);
  const user = userEvent.setup();

  renderEditor();

  await user.click(await screen.findByRole("button", { name: "Сдвинуть «Батон нарезной» раньше" }));

  expect(api.put).toHaveBeenCalledWith("/StudyMenu/items/order", { ids: [11, 10, 13, 14, 15, 12] });
  expect(screen.getByRole("button", { name: "Сдвинуть «Батон нарезной» раньше" })).toBeDisabled();
});
