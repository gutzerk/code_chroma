import { findPromptLines, findPromptRow } from "./promptNav";

/** Keys a fullscreen claude scrolls its own transcript with (checked live on claude 2.1.332): about half a screen per page key. */
export const PAGE_UP = "\x1b[5~";
export const PAGE_DOWN = "\x1b[6~";
/** Ctrl+End: the transcript's bottom, where the live prompt is. */
export const TRANSCRIPT_END = "\x1b[1;5F";
/** At most this many page steps per jump (~12 rows each), so a lost prompt cannot scroll forever. */
export const MAX_SEEK_STEPS = 200;
/** Unchanged screens in a row that mean an end is reached; one alone may be a key the TUI dropped. */
const STALLS_AT_END = 2;

/** What a seek drives: the visible screen's rows, a way to type into the PTY, and a wait for the TUI's repaint. */
export interface AltScreenDriver {
  rows(): string[];
  send(data: string): void;
  settled(): Promise<void>;
}

type Direction = "up" | "down";

/** Which way the target lies from what is on screen: above the first visible prompt (or under the pinned header row) is up. */
function directionFor(lines: readonly (number | null)[], index: number): Direction {
  if (lines[index - 1] === 0) return "up";
  const visible = lines.flatMap((line, i) => (line === null ? [] : [i + 1]));
  if (visible.length === 0) return "up";
  return index < Math.min(...visible) ? "up" : "down";
}

function opposite(direction: Direction): string {
  return direction === "up" ? PAGE_DOWN : PAGE_UP;
}

/** After a miss: pages back by the net distance the seek moved, so the user is left where it began. */
async function returnToStart(driver: AltScreenDriver, moves: readonly Direction[], cancelled: () => boolean): Promise<void> {
  const net = moves.reduce((sum, move) => sum + (move === "up" ? 1 : -1), 0);
  for (let i = 0; i < Math.abs(net) && !cancelled(); i++) {
    driver.send(opposite(net > 0 ? "up" : "down"));
    await driver.settled();
  }
}

/** Pages a fullscreen TUI's transcript until prompt `index` (1-based) echoes below the pinned top row; its row, or null if never found (the screen is then paged back to where it began). */
export async function seekPromptOnAltScreen(
  driver: AltScreenDriver,
  prompts: readonly { text: string }[],
  index: number,
  cancelled: () => boolean = () => false,
  maxSteps = MAX_SEEK_STEPS,
): Promise<number | null> {
  let direction: Direction | null = null;
  let reversed = false;
  let stalls = 0;
  let previous: readonly string[] | null = null;
  const moves: Direction[] = [];
  let lastSent: Direction | null = null;
  const miss = async () => {
    await returnToStart(driver, moves, cancelled);
    return null;
  };
  for (let step = 0; step <= maxSteps; step++) {
    if (cancelled()) return null;
    const rows = driver.rows();
    const lines = findPromptLines(rows, prompts);
    const row = findPromptRow(rows, prompts, index);
    if (row !== null && row > 0) return row;
    const moved = previous !== null && !sameRows(rows, previous);
    if (moved && lastSent) moves.push(lastSent);
    stalls = previous !== null && !moved ? stalls + 1 : 0;
    if (direction === null) direction = row === 0 ? "up" : directionFor(lines, index);
    else if (stalls >= STALLS_AT_END) {
      // No progress: this end of the transcript is reached.
      if (row === 0) return 0;
      if (reversed) return miss();
      direction = direction === "up" ? "down" : "up";
      reversed = true;
      stalls = 0;
    }
    previous = rows;
    if (step === maxSteps) break;
    lastSent = direction;
    driver.send(direction === "up" ? PAGE_UP : PAGE_DOWN);
    await driver.settled();
  }
  return miss();
}

function sameRows(a: readonly string[], b: readonly string[]): boolean {
  return a.length === b.length && a.every((row, i) => row === b[i]);
}
