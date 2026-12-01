import React from "react";

interface NormalizedCharMap {
  normalized: string;
  sourceIndexes: number[];
}

const SEPARATOR_REGEX = /[\s\-_/\\.,;:()[\]{}]+/g;

export function normalizeSearchText(value: string | number | null | undefined): string {
  return String(value ?? "")
    .toLowerCase()
    .replace(/ё/g, "е")
    .replace(SEPARATOR_REGEX, "");
}

function buildNormalizedCharMap(value: string): NormalizedCharMap {
  const source = value ?? "";
  let normalized = "";
  const sourceIndexes: number[] = [];

  for (let index = 0; index < source.length; index += 1) {
    const normalizedChar = normalizeSearchText(source[index]);
    if (!normalizedChar) continue;

    normalized += normalizedChar;
    sourceIndexes.push(index);
  }

  return { normalized, sourceIndexes };
}

export function includesNormalized(value: string | number | null | undefined, query: string): boolean {
  const normalizedQuery = normalizeSearchText(query);
  if (!normalizedQuery) return true;
  return normalizeSearchText(value).includes(normalizedQuery);
}

/** Слова запроса в нормализованном виде, без пустых и повторов. */
function getSearchTerms(query: string): string[] {
  return Array.from(new Set(query.split(/\s+/).map(normalizeSearchText).filter(Boolean)));
}

/** Строка подходит, если запрос целиком есть в одной ячейке или каждое его слово есть в какой-нибудь из ячеек. */
export function matchesSearch(cells: string[], query: string): boolean {
  const normalizedQuery = normalizeSearchText(query);
  if (!normalizedQuery) return true;

  const normalizedCells = cells.map(normalizeSearchText);
  if (normalizedCells.some((cell) => cell.includes(normalizedQuery))) return true;
  return getSearchTerms(query).every((term) => normalizedCells.some((cell) => cell.includes(term)));
}

/** Непересекающиеся вхождения: запроса целиком, а если его нет, то отдельных слов. */
function findMatchRanges(normalizedText: string, query: string): Array<{ start: number; end: number }> {
  const normalizedQuery = normalizeSearchText(query);
  const terms = normalizedText.includes(normalizedQuery) ? [normalizedQuery] : getSearchTerms(query);

  const ranges = terms.flatMap((term) => {
    const found: Array<{ start: number; end: number }> = [];
    let start = normalizedText.indexOf(term);
    while (start !== -1) {
      found.push({ start, end: start + term.length - 1 });
      start = normalizedText.indexOf(term, start + term.length);
    }
    return found;
  });

  return ranges
    .sort((a, b) => a.start - b.start)
    .reduce<Array<{ start: number; end: number }>>((merged, range) => {
      const last = merged[merged.length - 1];
      if (last && range.start <= last.end) last.end = Math.max(last.end, range.end);
      else merged.push(range);
      return merged;
    }, []);
}

export function highlightMatches(text: string | number | null | undefined, query: string): React.ReactNode {
  const sourceText = String(text ?? "");
  const normalizedQuery = normalizeSearchText(query);

  if (!sourceText || !normalizedQuery) return sourceText;

  const { normalized, sourceIndexes } = buildNormalizedCharMap(sourceText);
  if (!normalized) return sourceText;

  const normalizedRanges = findMatchRanges(normalized, query);
  if (normalizedRanges.length === 0) return sourceText;

  const sourceRanges = normalizedRanges.map(({ start, end }) => ({
    start: sourceIndexes[start],
    end: sourceIndexes[end],
  }));

  const nodes: React.ReactNode[] = [];
  let cursor = 0;

  sourceRanges.forEach((range, index) => {
    if (cursor < range.start) {
      nodes.push(sourceText.slice(cursor, range.start));
    }

    nodes.push(
      <mark key={`${range.start}-${range.end}-${index}`}>
        {sourceText.slice(range.start, range.end + 1)}
      </mark>,
    );

    cursor = range.end + 1;
  });

  if (cursor < sourceText.length) {
    nodes.push(sourceText.slice(cursor));
  }

  return <>{nodes}</>;
}

/** Внутрь этих элементов <mark> не вставить. */
const UNMARKABLE_TAGS = new Set<unknown>(["select", "textarea", "option", "video", "audio", "svg"]);

/** Весь видимый текст узла: по нему ищет таблица. */
export function getReactNodeText(node: React.ReactNode): string {
  if (typeof node === "string" || typeof node === "number") return String(node);
  if (Array.isArray(node)) {
    return node
      .map(getReactNodeText)
      .filter(Boolean)
      .join(" ");
  }
  if (React.isValidElement<{ children?: React.ReactNode }>(node) && !UNMARKABLE_TAGS.has(node.type)) {
    return getReactNodeText(node.props.children);
  }
  return "";
}

/** Подсветка и в простом тексте, и внутри разметки ячейки. */
export function highlightNode(node: React.ReactNode, query: string): React.ReactNode {
  if (!normalizeSearchText(query)) return node;
  if (typeof node === "string" || typeof node === "number") return highlightMatches(node, query);
  if (Array.isArray(node)) return React.Children.map(node, (child) => highlightNode(child, query));

  if (!React.isValidElement<{ children?: React.ReactNode }>(node)) return node;
  // У компонентов children может быть чем угодно, поэтому заходим только в обычные теги.
  const isPlain = typeof node.type === "string" || node.type === React.Fragment;
  if (!isPlain || UNMARKABLE_TAGS.has(node.type) || node.props.children == null) return node;
  return React.cloneElement(node, undefined, highlightNode(node.props.children, query));
}
