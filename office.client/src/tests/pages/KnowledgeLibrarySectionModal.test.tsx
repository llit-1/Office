import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, expect, it, vi } from "vitest";
import KnowledgeLibrarySectionModal from "../../Pages/KnowledgeLibrary/KnowledgeLibrarySectionModal";
import type { KnowledgeAdminSection } from "../../Pages/KnowledgeLibrary/knowledgeLibrary.types";

const api = vi.hoisted(() => ({ post: vi.fn(), put: vi.fn(), delete: vi.fn(), get: vi.fn() }));
vi.mock("../../Services/api", () => ({
  default: { post: api.post, put: api.put, delete: api.delete },
  get: api.get,
  getApiBaseUrl: () => "",
  getFriendlyErrorMessage: (_err: unknown, fallback: string) => fallback,
}));

const section: KnowledgeAdminSection = {
  id: "15168cad-d44d-4d4e-ab72-1af1f654c87a",
  title: "Паспорта качества",
  description: "",
  hasCover: false,
  lastIndexedAtUtc: null,
  indexStatus: "Ready",
  rootPath: "\\files\library\passports",
  isActive: true,
  sortOrder: 0,
  indexError: null,
};

beforeEach(() => {
  api.put.mockReset().mockResolvedValue(section);
  api.post.mockReset().mockResolvedValue(section);
});

it("has no access block and saves a section without roles", async () => {
  const onChanged = vi.fn();
  render(<KnowledgeLibrarySectionModal isOpen section={section} onClose={vi.fn()} onChanged={onChanged} />);

  expect(screen.queryByText("Все пользователи библиотеки")).not.toBeInTheDocument();
  expect(screen.queryByText("Доступ к разделу")).not.toBeInTheDocument();

  fireEvent.change(screen.getByLabelText("Название раздела"), { target: { value: "Паспорта" } });
  fireEvent.click(screen.getByRole("button", { name: "Сохранить" }));

  await waitFor(() => expect(onChanged).toHaveBeenCalled());
  const [url, body] = api.put.mock.calls[0] as [string, FormData];
  expect(url).toBe(`/KnowledgeLibrary/admin/sections/${section.id}`);
  expect(body.get("Title")).toBe("Паспорта");
  expect(body.has("AvailableToAll")).toBe(false);
  expect(body.has("RoleIds")).toBe(false);
});
