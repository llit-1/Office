import { render } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import ReplaceVideoModal from "../../Pages/VideoDevices/components/ReplaceVideoModal";

const optionsOf = (name: string) =>
  Array.from(document.querySelectorAll<HTMLOptionElement>(`select[name="${name}"] option`))
    .map((option) => option.value)
    .filter(Boolean);

describe("ReplaceVideoModal", () => {
  it("offers library videos that no device plays yet as the replacement", () => {
    render(
      <ReplaceVideoModal
        isOpen
        usedVideoNames={["TV1_27112026.mp4"]}
        libraryVideoNames={["TV1_03122026.mp4", "TV1_27112026.mp4"]}
        replaceFromVideo=""
        replaceToVideo=""
        onReplaceFromVideoChange={vi.fn()}
        onReplaceToVideoChange={vi.fn()}
        onClose={vi.fn()}
        onReplace={vi.fn()}
      />,
    );

    expect(optionsOf("replaceFrom")).toEqual(["TV1_27112026.mp4"]);
    expect(optionsOf("replaceTo")).toEqual(["TV1_03122026.mp4", "TV1_27112026.mp4"]);
  });
});
