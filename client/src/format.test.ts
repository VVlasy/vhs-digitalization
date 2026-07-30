import { describe, expect, it } from "vitest";
import { bytes, deckStateName, elapsed, jobStateName, severity } from "./format";

describe("jobStateName", () => {
  it("maps the enum values the status hub sends", () => {
    expect(jobStateName(0)).toBe("Idle");
    expect(jobStateName(6)).toBe("Capturing");
    expect(jobStateName(10)).toBe("Done");
  });

  it("does not pretend to know an unmapped value", () => {
    // A server-side enum addition should show up as unknown, not as the wrong state.
    expect(jobStateName(99)).toBe("State 99");
  });
});

describe("deckStateName", () => {
  it("maps the observed transport states", () => {
    expect(deckStateName(0)).toBe("Unknown");
    expect(deckStateName(2)).toBe("Playing");
    expect(deckStateName(3)).toBe("Winding");
  });

  it("falls back to Unknown rather than inventing a state", () => {
    expect(deckStateName(42)).toBe("Unknown");
  });
});

describe("elapsed", () => {
  it("formats the .NET TimeSpan the status carries", () => {
    expect(elapsed("01:23:45.6789")).toBe("01:23:45");
    expect(elapsed("00:00:09")).toBe("00:00:09");
  });

  it("handles a missing value", () => {
    expect(elapsed(undefined)).toBe("00:00:00");
  });
});

describe("bytes", () => {
  it("scales to a readable unit", () => {
    expect(bytes(0)).toBe("0 B");
    expect(bytes(512)).toBe("512 B");
    expect(bytes(1536)).toBe("1.5 KB");
    expect(bytes(40 * 1024 ** 3)).toBe("40.0 GB");
  });
});

describe("severity", () => {
  it("treats a detector-decided or timed-out end as needing attention", () => {
    expect(severity("SuspectedEnd")).toBe("warn");
    expect(severity("TimeoutTerminated")).toBe("warn");
    expect(severity("NeedsReview")).toBe("warn");
  });

  it("treats a clean capture as good and a failure as bad", () => {
    expect(severity("Done")).toBe("ok");
    expect(severity("Captured")).toBe("ok");
    expect(severity("Failed")).toBe("bad");
    expect(severity("Aborted")).toBe("bad");
  });

  it("has no opinion about in-flight states", () => {
    expect(severity("Capturing")).toBe("");
  });
});
