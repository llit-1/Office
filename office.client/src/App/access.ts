import type { MenuPart } from "../menuParts/menuParts";

/** Роль с `*` в конце пускает по любой роли с этим префиксом: `KnowledgeLibrary_*` — роль любого раздела библиотеки. */
function matchesRole(userRoles: string[], required: string): boolean {
  if (!required.endsWith("*")) return userRoles.includes(required);
  const prefix = required.slice(0, -1);
  return userRoles.some((role) => role.startsWith(prefix));
}

export function hasRequiredRole(userRoles: string[], requiredRole?: string | string[]): boolean {
  if (!requiredRole) {
    return true;
  }

  if (Array.isArray(requiredRole)) {
    return requiredRole.some((role) => matchesRole(userRoles, role));
  }

  return matchesRole(userRoles, requiredRole);
}

export function getAvailableMenuParts(menuParts: MenuPart[], userRoles: string[]): MenuPart[] {
  return menuParts.filter((part) => hasRequiredRole(userRoles, part.requiredRole));
}
