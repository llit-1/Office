// Inline SVG glyphs shared by the task pane (24x24 stroke icons from the "Рабочий лист" design).
function glyph(d: string, size: number): string {
  return `<svg width="${size}" height="${size}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true" focusable="false"><path d="${d}"/></svg>`;
}

export const icons = {
  tick: glyph("M4.5 12.5 10 18 20 6", 15),
  edit: glyph("M15.5 5.5l3 3M4 20l4.4-1L21 6.4 17.6 3 5 15.6z", 16),
  chevron: glyph("M9 6l6 6-6 6", 14),
};
