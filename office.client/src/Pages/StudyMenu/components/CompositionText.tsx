import { parseCompositionLine } from "../studyMenu.utils";
import styles from "../StudyMenu.module.css";

type CompositionTextProps = {
  text: string;
};

/** Состав с разметкой **жирный** и ==выделение==, отрисованный элементами React без innerHTML. */
export default function CompositionText({ text }: CompositionTextProps) {
  const paragraphs = text.split(/\n{2,}/).filter((paragraph) => paragraph.trim().length > 0);

  return (
    <div className={styles.composition}>
      {paragraphs.map((paragraph, paragraphIndex) => (
        <p key={paragraphIndex}>
          {paragraph.split("\n").map((line, lineIndex) => (
            <span key={lineIndex} className={styles.compositionLine}>
              {parseCompositionLine(line).map((segment, segmentIndex, segments) => {
                // В части составов с Tilda после «Основа:» нет пробела: подпись иначе слипается с текстом.
                const next = segments[segmentIndex + 1];
                const gap = segment.text.endsWith(":") && next && !/^\s/.test(next.text) ? " " : "";
                if (segment.style === "bold") return <strong key={segmentIndex}>{segment.text}{gap}</strong>;
                if (segment.style === "accent") return <strong key={segmentIndex} className={styles.accent}>{segment.text}</strong>;
                return <span key={segmentIndex}>{segment.text}</span>;
              })}
            </span>
          ))}
        </p>
      ))}
    </div>
  );
}
