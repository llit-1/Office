// Full Markdown for modern Excel. Loaded on demand, so the Excel 2016 build never runs it:
// current marked and DOMPurify do not support Internet Explorer 11.
import { marked } from "marked";
import DOMPurify from "dompurify";

export function renderMarkdown(text: string): string {
  // No images, media, forms or inline styles: model output must not be able to
  // load remote resources (which could leak workbook data via URLs).
  return DOMPurify.sanitize(marked.parse(text, { async: false }) as string, {
    FORBID_TAGS: ["img", "image", "svg", "video", "audio", "source", "picture", "iframe", "object", "embed", "form", "input", "style", "link"],
    FORBID_ATTR: ["style", "srcset", "background", "poster"],
  });
}
