import type { ReactNode } from "react";
import { Link, useInRouterContext } from "react-router-dom";
import { parseMarkdown, type MarkdownBlock } from "./markdownBlocks";
import styles from "./Markdown.module.css";

/**
 * Markdown ответов модели без библиотек и без innerHTML: текст разбирается в элементы React,
 * поэтому HTML из ответа показывается как текст. Поддерживается то, что модель пишет чаще всего.
 */

const SAFE_LINK = /^(https?:|mailto:)/i;
/** Внутренние ссылки только в разделы, которые сервер ставит источниками ответа: библиотека, заказы, карточка ТТ, отчёты. */
const INTERNAL_LINK = /^\/(KnowledgeLibrary(\?|$)|Orders$|TT\/Edit\/[0-9a-f-]{36}$|Reports\/(Franchisee|Other)$)/i;

function InternalLink({ to, children }: { to: string; children: ReactNode }) {
  const inRouter = useInRouterContext();
  return inRouter ? <Link to={to}>{children}</Link> : <a href={to}>{children}</a>;
}
const INLINE = /(`[^`]+`)|(\*\*[^*]+\*\*|__[^_]+__)|(\*[^*\s][^*]*\*|_[^_\s][^_]*_)|(\[[^\]]+\]\([^)\s]+\))/;

function renderInline(text: string, keyPrefix = "i"): ReactNode[] {
  const nodes: ReactNode[] = [];
  let rest = text;
  let counter = 0;

  while (rest.length > 0) {
    const match = INLINE.exec(rest);
    if (!match) {
      nodes.push(rest);
      break;
    }

    if (match.index > 0) nodes.push(rest.slice(0, match.index));
    const token = match[0];
    const key = `${keyPrefix}-${counter++}`;

    if (match[1]) {
      nodes.push(<code key={key} className={styles.inlineCode}>{token.slice(1, -1)}</code>);
    } else if (match[2]) {
      nodes.push(<strong key={key}>{renderInline(token.slice(2, -2), key)}</strong>);
    } else if (match[3]) {
      nodes.push(<em key={key}>{renderInline(token.slice(1, -1), key)}</em>);
    } else {
      const link = /^\[([^\]]+)\]\(([^)\s]+)\)$/.exec(token);
      const label = link?.[1] ?? token;
      const href = link?.[2] ?? "";
      if (SAFE_LINK.test(href)) {
        nodes.push(<a key={key} href={href} target="_blank" rel="noopener noreferrer">{label}</a>);
      } else if (INTERNAL_LINK.test(href)) {
        nodes.push(<InternalLink key={key} to={href}>{label}</InternalLink>);
      } else {
        nodes.push(label);
      }
    }

    rest = rest.slice(match.index + token.length);
  }

  return nodes;
}

function renderBlock(block: MarkdownBlock, key: number): ReactNode {
  switch (block.kind) {
    case "heading":
      return <p key={key} className={styles.heading} data-level={Math.min(block.level, 3)}>{renderInline(block.text)}</p>;
    case "paragraph":
      return (
        <p key={key} className={styles.paragraph}>
          {block.lines.flatMap((line, lineIndex) => (lineIndex === 0
            ? renderInline(line, `l${lineIndex}`)
            : [<br key={`br${lineIndex}`} />, ...renderInline(line, `l${lineIndex}`)]))}
        </p>
      );
    case "code":
      return <pre key={key} className={styles.code}><code>{block.text}</code></pre>;
    case "list": {
      const items = block.items.map((item, itemIndex) => <li key={itemIndex}>{renderInline(item)}</li>);
      return block.ordered
        ? <ol key={key} className={styles.list} start={block.start}>{items}</ol>
        : <ul key={key} className={styles.list}>{items}</ul>;
    }
    case "quote":
      return <blockquote key={key} className={styles.quote}>{renderInline(block.lines.join(" "))}</blockquote>;
    case "table":
      return (
        <div key={key} className={styles.tableScroll}>
          <table className={styles.table}>
            <thead>
              <tr>{block.header.map((cell, cellIndex) => <th key={cellIndex}>{renderInline(cell)}</th>)}</tr>
            </thead>
            <tbody>
              {block.rows.map((row, rowIndex) => (
                <tr key={rowIndex}>{row.map((cell, cellIndex) => <td key={cellIndex}>{renderInline(cell)}</td>)}</tr>
              ))}
            </tbody>
          </table>
        </div>
      );
    case "rule":
      return <hr key={key} className={styles.rule} />;
    default:
      return assertNever(block);
  }
}

function assertNever(value: never): never {
  throw new Error(`Неизвестный блок: ${JSON.stringify(value)}`);
}

export default function Markdown({ text }: { text: string }) {
  return <div className={styles.markdown}>{parseMarkdown(text).map(renderBlock)}</div>;
}
