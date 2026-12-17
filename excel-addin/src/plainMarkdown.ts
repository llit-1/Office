// Minimal Markdown for Excel 2016 (Internet Explorer 11) and for the first moments before
// the full renderer loads. Everything is escaped first; only the fixed tags below are added,
// so model output cannot inject markup.

const escape = (text: string) =>
  text.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;").replace(/'/g, "&#39;");

/** Code spans first, so bold markers inside them stay as text and tags never cross. */
function inline(line: string): string {
  return line
    .split("`")
    .map((part, i, all) => {
      const isCode = i % 2 === 1 && i < all.length - 1;
      if (isCode) return `<code>${escape(part)}</code>`;
      const text = escape(i % 2 === 1 ? "`" + part : part);
      return text.replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>");
    })
    .join("");
}

export function renderPlainMarkdown(text: string): string {
  const out: string[] = [];
  // Fences count only at the start of a line.
  const parts = text.split(/(?:^|\n)```/);
  parts.forEach((part, i) => {
    if (i % 2 === 1) {
      // Fenced code: drop the language tag on the first line.
      out.push(`<pre><code>${escape(part.replace(/^[^\n]*\n/, ""))}</code></pre>`);
      return;
    }
    const lines = part.split("\n").map((line) => {
      const heading = /^#{1,6}\s+(.*)$/.exec(line);
      if (heading) return `<strong>${inline(heading[1])}</strong>`;
      const bullet = /^\s*[-*]\s+(.*)$/.exec(line);
      if (bullet) return `• ${inline(bullet[1])}`;
      return inline(line);
    });
    out.push(lines.join("<br>"));
  });
  return out.join("");
}
