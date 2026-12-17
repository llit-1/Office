import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { configureStore } from "@reduxjs/toolkit";
import { NotificationsProvider } from "@toolpad/core";
import { Provider } from "react-redux";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import Assistant from "../../Pages/Assistant/Assistant";
import AssistantLimits from "../../Pages/Assistant/AssistantLimits";
import Markdown from "../../Pages/Assistant/components/Markdown";
import { formatTokens, parseLimitInput } from "../../Pages/Assistant/assistant.utils";
import backButton from "../../Store/stateForBackButtonSlice";
import pageTitle from "../../Store/stateForPageTitleSlice";
import userDataReducer from "../../Store/userDataSlice";

const api = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn(), put: vi.fn(), del: vi.fn() }));

vi.mock("../../Services/api", () => {
  class ApiError extends Error {
    status?: number;
    constructor(message?: string, status?: number) {
      super(message);
      this.status = status;
    }
  }
  return {
    ApiError,
    get: api.get,
    post: api.post,
    put: api.put,
    del: api.del,
    callApi: async (promise: Promise<unknown>) => {
      try {
        return { ok: true, data: await promise };
      } catch (error) {
        return { ok: false, error };
      }
    },
    getAccessToken: () => "token",
    setAccessToken: vi.fn(),
    refreshSession: vi.fn(),
    getApiBaseUrl: () => "/api",
    getFriendlyErrorMessage: (error: unknown, fallback: string) => (error instanceof Error && error.message) || fallback,
  };
});

const fetchMock = vi.fn();

function streamResponse(events: object[]) {
  const encoder = new TextEncoder();
  const body = new ReadableStream<Uint8Array>({
    start(controller) {
      // Строки режутся посередине, как это бывает в сети.
      const text = events.map((event) => JSON.stringify(event)).join("\n") + "\n";
      const middle = Math.floor(text.length / 2);
      controller.enqueue(encoder.encode(text.slice(0, middle)));
      controller.enqueue(encoder.encode(text.slice(middle)));
      controller.close();
    },
  });
  return new Response(body, { status: 200, headers: { "Content-Type": "application/x-ndjson" } });
}

function renderPage(roles: string[], path = "/Assistant") {
  const store = configureStore({
    reducer: { userData: userDataReducer, backButton, pageTitle },
    preloadedState: { userData: { newNotifications: [], activeNotifications: [], roles, loaded: true } },
  });
  return render(
    <Provider store={store}>
      <MemoryRouter initialEntries={[path]}>
        <NotificationsProvider>
          <Routes>
            <Route path="/Assistant" element={<Assistant />} />
            <Route path="/Assistant/Limits" element={<AssistantLimits />} />
            <Route path="/KnowledgeLibrary" element={<p>Страница библиотеки</p>} />
          </Routes>
        </NotificationsProvider>
      </MemoryRouter>
    </Provider>,
  );
}

const MODES = [
  { id: "fast", title: "Быстро", description: "Отвечает сразу." },
  { id: "think", title: "Думать", description: "Сначала рассуждает." },
];

function mockServer(options: { chats?: object[]; usage?: { used: number; limit: number }; modes?: object[]; chatMode?: string } = {}) {
  api.get.mockImplementation((url: string) => {
    if (url === "/Assistant/modes") return Promise.resolve(options.modes ?? []);
    if (url === "/Assistant/chats") return Promise.resolve(options.chats ?? []);
    if (url === "/Assistant/usage") return Promise.resolve({ month: "2026-12-01", ...(options.usage ?? { used: 0, limit: 1_000_000 }) });
    if (url === "/Assistant/chats/5") {
      return Promise.resolve({
        id: 5,
        title: "Старый",
        ...(options.chatMode ? { mode: options.chatMode } : {}),
        messages: [{ id: 1, role: "user", content: "Как дела?", createdAtUtc: "", attachments: [] }],
      });
    }
    return Promise.reject(new Error(`unexpected ${url}`));
  });
}

beforeEach(() => {
  api.get.mockReset();
  api.post.mockReset();
  api.put.mockReset();
  api.del.mockReset();
  fetchMock.mockReset();
  vi.stubGlobal("fetch", fetchMock);
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("Assistant chat", () => {
  it("streams the answer, renders it as markdown and adds the chat to the list", async () => {
    mockServer();
    fetchMock.mockResolvedValue(streamResponse([
      { type: "start", chatId: 9, title: "Сравни продажи", userMessageId: 30 },
      { type: "delta", text: "**Итог:** " },
      { type: "delta", text: "выручка выросла" },
      { type: "done", messageId: 31, tokensUsed: 120, usage: { used: 120, limit: 1_000_000, month: "2026-12-01" } },
    ]));
    renderPage(["Assistant"]);

    await userEvent.type(await screen.findByLabelText("Сообщение"), "Сравни продажи{Enter}");

    expect(await screen.findByText("выручка выросла", { exact: false })).toBeInTheDocument();
    expect(screen.getByText("Итог:").tagName).toBe("STRONG");
    expect(within(screen.getByRole("navigation", { name: "Чаты" })).getByText("Сравни продажи")).toBeInTheDocument();
    expect(screen.getByLabelText("Сообщение")).toHaveValue("");
    expect(screen.getByText(/Осталось/)).toHaveTextContent("Осталось 999,9 тыс. из 1 млн");

    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toBe("/api/Assistant/messages");
    expect(JSON.parse(String(init.body))).toEqual({ chatId: null, text: "Сравни продажи", attachmentIds: [], mode: "fast" });
    expect(init.headers).toMatchObject({ Authorization: "Bearer token" });
  });

  it("sends uploaded files with the message into the opened chat", async () => {
    mockServer({ chats: [{ id: 5, title: "Старый", updatedAtUtc: "" }] });
    api.post.mockResolvedValue({ id: 77, fileName: "план.xlsx", charCount: 500, truncated: true });
    fetchMock.mockResolvedValue(streamResponse([
      { type: "start", chatId: 5, title: "Старый", userMessageId: 40 },
      { type: "delta", text: "Готово" },
      { type: "done", messageId: 41, tokensUsed: 10, usage: { used: 10, limit: 100, month: "2026-12-01" } },
    ]));
    renderPage(["Assistant"]);

    await userEvent.click(await screen.findByRole("button", { name: /^Старый/ }));
    expect(await screen.findByText("Как дела?")).toBeInTheDocument();
    await userEvent.upload(screen.getByTestId("assistant-file-input"), new File(["x"], "план.xlsx"));
    expect(await screen.findByText("Обрезан: модель видит начало")).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: "Отправить" }));

    expect(await screen.findByText("Готово")).toBeInTheDocument();
    const body = JSON.parse(String((fetchMock.mock.calls[0] as [string, RequestInit])[1].body));
    expect(body).toEqual({ chatId: 5, text: "", attachmentIds: [77], mode: "fast" });
    expect(screen.queryByRole("button", { name: "Убрать файл план.xlsx" })).not.toBeInTheDocument();
  });

  it("refuses a file over the size limit without uploading it", async () => {
    mockServer();
    renderPage(["Assistant"]);
    const bigFile = new File(["x"], "Продажи отчёт.xlsx");
    Object.defineProperty(bigFile, "size", { value: 26 * 1024 * 1024 });

    await userEvent.upload(await screen.findByTestId("assistant-file-input"), bigFile);

    expect(await screen.findByText("Продажи отчёт.xlsx: файл больше 25 МБ.")).toBeInTheDocument();
    expect(api.post).not.toHaveBeenCalled();
  });

  it("shows the library search while it runs and links the sources to the library", async () => {
    mockServer();
    const encoder = new TextEncoder();
    let push: (event: object) => void = () => {};
    let finish: () => void = () => {};
    fetchMock.mockResolvedValue(new Response(new ReadableStream<Uint8Array>({
      start(controller) {
        push = (event) => controller.enqueue(encoder.encode(JSON.stringify(event) + "\n"));
        finish = () => controller.close();
      },
    }), { status: 200 }));
    renderPage(["Assistant"]);

    await userEvent.type(await screen.findByLabelText("Сообщение"), "Как вернуть брак?{Enter}");
    push({ type: "start", chatId: 3, title: "Как вернуть брак?", userMessageId: 10 });
    push({ type: "status", text: "Ищу в библиотеке знаний: возврат брака" });
    expect(await screen.findByText("Ищу в библиотеке знаний: возврат брака")).toBeInTheDocument();

    push({ type: "delta", text: "Актом в течение 3 дней.\n\n**Источники из библиотеки знаний:**\n- [Регламент брака.docx](/KnowledgeLibrary?section=abc&path=%D0%9E)" });
    push({ type: "done", messageId: 11, tokensUsed: 50, usage: { used: 50, limit: 1_000_000, month: "2026-12-01" } });
    finish();

    // После done ответ получает настоящий id и перерисовывается: ссылку берём уже из него.
    await screen.findByRole("button", { name: "Отправить" });
    await userEvent.click(screen.getByRole("link", { name: "Регламент брака.docx" }));
    expect(await screen.findByText("Страница библиотеки")).toBeInTheDocument();
    expect(screen.queryByText("Ищу в библиотеке знаний: возврат брака")).not.toBeInTheDocument();
  });

  it("shows a file from the answer and downloads it with the token header", async () => {
    mockServer();
    const blob = new Blob(["xlsx"]);
    const getChatsAndUsage = api.get.getMockImplementation()!;
    api.get.mockImplementation((url: string, config?: object) => (
      url === "/Assistant/files/77" ? Promise.resolve(blob) : getChatsAndUsage(url, config)
    ));
    const createObjectURL = vi.fn(() => "blob:file");
    // В jsdom нет createObjectURL: подставляем свои.
    Object.assign(URL, { createObjectURL, revokeObjectURL: vi.fn() });
    const click = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});
    fetchMock.mockResolvedValue(streamResponse([
      { type: "start", chatId: 3, title: "Сводка", userMessageId: 10 },
      { type: "status", text: "Собираю файл" },
      { type: "file", file: { id: 77, fileName: "Сводка по точкам.xlsx", sizeBytes: 14_336 } },
      { type: "delta", text: "В файле итоги по трём точкам." },
      { type: "done", messageId: 11, tokensUsed: 50, usage: { used: 50, limit: 1_000_000, month: "2026-12-01" } },
    ]));
    renderPage(["Assistant"]);

    await userEvent.type(await screen.findByLabelText("Сообщение"), "Сделай сводку в Excel{Enter}");
    await screen.findByRole("button", { name: "Отправить" });
    const tile = screen.getByRole("button", { name: "Скачать Сводка по точкам.xlsx" });
    expect(tile).toHaveTextContent("Скачать · 14 КБ");

    await userEvent.click(tile);

    await waitFor(() => expect(click).toHaveBeenCalledTimes(1));
    expect(api.get).toHaveBeenCalledWith("/Assistant/files/77", { responseType: "blob" });
    expect(createObjectURL).toHaveBeenCalledWith(blob);
    expect((click.mock.contexts[0] as HTMLAnchorElement).download).toBe("Сводка по точкам.xlsx");
    click.mockRestore();
  });

  it("sends the chosen answer mode and restores the mode of an opened chat", async () => {
    mockServer({ modes: MODES, chats: [{ id: 5, title: "Старый", updatedAtUtc: "2026-12-01T10:00:00Z" }], chatMode: "think" });
    fetchMock.mockResolvedValue(streamResponse([
      { type: "start", chatId: 9, title: "Посчитай", userMessageId: 30 },
      { type: "status", text: "Думаю…" },
      { type: "delta", text: "Готово." },
      { type: "done", messageId: 31, tokensUsed: 10, usage: { used: 10, limit: 1_000_000, month: "2026-12-01" } },
    ]));
    renderPage(["Assistant"]);

    const select = await screen.findByRole("combobox", { name: "Режим ответа" });
    expect(select).toHaveValue("fast");
    fireEvent.change(select, { target: { value: "think" } });
    await userEvent.type(screen.getByLabelText("Сообщение"), "Посчитай{Enter}");

    await screen.findByText("Готово.");
    const [, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(JSON.parse(String(init.body))).toMatchObject({ chatId: null, mode: "think" });

    await userEvent.click(await screen.findByRole("button", { name: /^Старый/ }));
    await screen.findByText("Как дела?");
    expect(screen.getByRole("combobox", { name: "Режим ответа" })).toHaveValue("think");
  });

  it("hides the mode switch when there is nothing to choose", async () => {
    mockServer({ modes: [MODES[0]] });
    renderPage(["Assistant"]);

    await screen.findByLabelText("Сообщение");
    expect(screen.queryByRole("combobox", { name: "Режим ответа" })).not.toBeInTheDocument();
  });

  it("shows what the chat can do and puts an example into the message field", async () => {
    mockServer();
    renderPage(["Assistant"]);

    expect(await screen.findByText("Разобрать файл")).toBeInTheDocument();
    expect(screen.queryByText("Найти в библиотеке знаний")).not.toBeInTheDocument();
    expect(screen.queryByText("Разобрать заказы точек")).not.toBeInTheDocument();
    expect(screen.queryByText("Продажи и списания точек")).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "«Напиши вежливое письмо поставщику о задержке поставки муки»" }));

    expect(screen.getByLabelText("Сообщение")).toHaveValue("Напиши вежливое письмо поставщику о задержке поставки муки");
    expect(api.post).not.toHaveBeenCalled();
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("mentions portal sections only to those who can open them", async () => {
    mockServer();
    renderPage(["Assistant", "KnowledgeLibrary_ABC", "Order_view", "ReportsFranchisee"]);

    expect(await screen.findByText("Найти в библиотеке знаний")).toBeInTheDocument();
    expect(screen.getByText("Разобрать заказы точек")).toBeInTheDocument();
    expect(screen.getByText("Продажи и списания точек")).toBeInTheDocument();
  });

  it("keeps the question and drops the empty answer when the provider fails", async () => {
    mockServer();
    fetchMock.mockResolvedValue(streamResponse([
      { type: "start", chatId: 9, title: "Привет", userMessageId: 30 },
      { type: "error", message: "Сервис ИИ перегружен.", messageId: null },
    ]));
    renderPage(["Assistant"]);

    await userEvent.type(await screen.findByLabelText("Сообщение"), "Привет{Enter}");

    await waitFor(() => expect(screen.getByRole("button", { name: "Отправить" })).toBeInTheDocument());
    expect(await screen.findByText("Сервис ИИ перегружен.")).toBeInTheDocument();
    expect(screen.getAllByRole("article")).toHaveLength(1);
    expect(screen.getByRole("article")).toHaveTextContent("Привет");
  });

  it("returns the text to the input when the server refuses the message", async () => {
    mockServer();
    fetchMock.mockResolvedValue(new Response(JSON.stringify({ message: "Лимит на этот месяц исчерпан." }), { status: 429 }));
    renderPage(["Assistant"]);

    await userEvent.type(await screen.findByLabelText("Сообщение"), "Привет{Enter}");

    await waitFor(() => expect(screen.getByLabelText("Сообщение")).toHaveValue("Привет"));
    expect(await screen.findByText("Лимит на этот месяц исчерпан.")).toBeInTheDocument();
    expect(screen.queryByRole("article")).not.toBeInTheDocument();
  });

  it("blocks the input when the monthly limit is used up", async () => {
    mockServer({ usage: { used: 100, limit: 100 } });
    renderPage(["Assistant"]);

    await waitFor(() => expect(screen.getByLabelText("Сообщение")).toBeDisabled());
    expect(screen.getByLabelText("Сообщение")).toHaveAttribute("placeholder", "Лимит на этот месяц исчерпан");
  });

  it("shows the limits link only to the admin", async () => {
    mockServer();
    const view = renderPage(["Assistant"]);
    await screen.findByText(/Осталось/);
    expect(screen.queryByRole("link", { name: "Лимиты пользователей" })).not.toBeInTheDocument();
    view.unmount();

    renderPage(["AssistantAdmin"]);
    expect(await screen.findByRole("link", { name: "Лимиты пользователей" })).toBeInTheDocument();
  });
});

describe("Assistant limits", () => {
  it("saves a personal limit and resets it to the default with an empty field", async () => {
    api.get.mockResolvedValue({
      defaultLimit: 1_000_000,
      month: "2026-12-01",
      users: [{ userId: 7, login: "ivanov", fullName: "Иванов Иван", used: 1500, limit: 5000, isPersonal: true }],
    });
    api.put.mockResolvedValue(undefined);
    renderPage(["AssistantAdmin"], "/Assistant/Limits");

    const input = await screen.findByLabelText("Лимит для Иванов Иван");
    expect(screen.getByText("1,5 тыс. из 5 тыс.")).toBeInTheDocument();

    await userEvent.clear(input);
    await userEvent.type(input, "20 000{Enter}");
    await waitFor(() => expect(api.put).toHaveBeenCalledWith("/Assistant/quotas/7", { monthlyTokenLimit: 20000 }));

    await userEvent.clear(input);
    fireEvent.blur(input);
    await waitFor(() => expect(api.put).toHaveBeenLastCalledWith("/Assistant/quotas/7", { monthlyTokenLimit: null }));
  });

  it("saves the models a user may work with and resets them to the default", async () => {
    api.get.mockResolvedValue({
      defaultLimit: 1_000_000,
      month: "2026-12-01",
      users: [{ userId: 7, login: "ivanov", fullName: "", used: 0, limit: 1_000_000, isPersonal: false, allowedModels: null }],
      models: [
        { id: "deepseek-flash", modes: "Быстро, Думать" },
        { id: "deepseek-v4-pro", modes: "Глубоко" },
      ],
    });
    api.put.mockResolvedValue(undefined);
    renderPage(["AssistantAdmin"], "/Assistant/Limits");

    await screen.findByLabelText("Лимит для ivanov");
    const select = document.querySelector<HTMLSelectElement>('select[name="models-7"]')!;
    expect(Array.from(select.options).map((option) => option.textContent)).toEqual([
      "по умолчанию",
      "deepseek-flash (Быстро, Думать)",
      "deepseek-v4-pro (Глубоко)",
      "все модели",
    ]);

    fireEvent.change(select, { target: { value: "deepseek-v4-pro" } });
    await waitFor(() => expect(api.put).toHaveBeenCalledWith("/Assistant/quotas/7/models", { models: ["deepseek-v4-pro"] }));

    fireEvent.change(select, { target: { value: "deepseek-flash,deepseek-v4-pro" } });
    await waitFor(() => expect(api.put).toHaveBeenLastCalledWith("/Assistant/quotas/7/models", { models: ["deepseek-flash", "deepseek-v4-pro"] }));
  });

  it("does not save a value that is not a number", async () => {
    api.get.mockResolvedValue({
      defaultLimit: 1_000_000,
      month: "2026-12-01",
      users: [{ userId: 7, login: "ivanov", fullName: "", used: 0, limit: 1_000_000, isPersonal: false }],
    });
    renderPage(["AssistantAdmin"], "/Assistant/Limits");

    const input = await screen.findByLabelText("Лимит для ivanov");
    await userEvent.type(input, "много{Enter}");

    expect(input).toHaveAttribute("aria-invalid", "true");
    expect(api.put).not.toHaveBeenCalled();
  });
});

describe("Markdown answers", () => {
  it("renders tables, lists and code from the model", () => {
    const { container } = render(<Markdown text={"## Итог\n\n| Точка | Выручка |\n|---|---|\n| Ленина | 100 |\n\n1. первый\n2. второй\n\n```sql\nSELECT 1\n```"} />);

    expect(within(container.querySelector("table")!).getByText("Ленина")).toBeInTheDocument();
    expect(container.querySelectorAll("ol li")).toHaveLength(2);
    expect(container.querySelector("pre code")).toHaveTextContent("SELECT 1");
  });

  it("shows html as text and drops unsafe links", () => {
    const { container } = render(<Markdown text={'<img src=x onerror="alert(1)"> [жми](javascript:alert(1)) [сайт](https://example.com)'} />);

    expect(container.querySelector("img")).toBeNull();
    expect(screen.getByText(/<img src=x/)).toBeInTheDocument();
    expect(screen.getAllByRole("link")).toHaveLength(1);
    expect(screen.getByRole("link")).toHaveAttribute("href", "https://example.com");
  });

  it("allows internal links only into the source sections", () => {
    const point = "/TT/Edit/0f8fad5b-d9cb-469f-a165-70867728950e";
    render(<Markdown text={`[док](/KnowledgeLibrary?section=1) [заказы](/Orders) [точка](${point}) [продажи](/Reports/Franchisee) [выход](/Logout) [чужой](//evil.example) [хвост](/Orders/settings)`} />);

    expect(screen.getAllByRole("link").map((link) => link.getAttribute("href"))).toEqual(["/KnowledgeLibrary?section=1", "/Orders", point, "/Reports/Franchisee"]);
  });
});

describe("assistant utils", () => {
  it("formats token counts compactly", () => {
    expect([formatTokens(950), formatTokens(12_400), formatTokens(1_000_000), formatTokens(2_500_000)])
      .toEqual(["950", "12,4 тыс.", "1 млн", "2,5 млн"]);
  });

  it("parses the limit field", () => {
    expect(parseLimitInput(" ")).toEqual({ ok: true, limit: null });
    expect(parseLimitInput("1 500 000")).toEqual({ ok: true, limit: 1_500_000 });
    expect(parseLimitInput("-5")).toEqual({ ok: false });
  });
});
