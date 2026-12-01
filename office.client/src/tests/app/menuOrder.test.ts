import { expect, it } from "vitest";
import { getAvailableMenuParts } from "../../App/access";
import { menuParts } from "../../menuParts/menuParts";

it("«Отчёты» идут первой плиткой после главной", () => {
  const roles = menuParts.flatMap((part) => part.requiredRole ?? []);

  expect(getAvailableMenuParts(menuParts, roles)[1].name).toBe("Отчёты");
});
