import { parseJson } from '../model/parse';
import type { TimelineDoc } from '../model/schema';
import { AccountError, problemOf } from './account';
import { formatSize, withoutPictures } from './export';
import { isEmbedded, isStored } from './images';

/**
 * Timelines saved to the signed-in account, kept by the server in server/ (Timelines.cs).
 * Only the owner's cookie opens them; nothing is kept in this browser.
 */

/** A row of the "My timelines" list. */
export interface SavedTimeline {
  id: string;
  title: string;
  /** Always on the home page; the rest fold away once there are more than three. */
  pinned: boolean;
  /** Bytes of the stored JSON. */
  size: number;
  updatedAt: string;
}

/** The session is over (or never was): the server answered 401. */
export class SignedOut extends AccountError {}

const call = (method: string, path: string, body?: string) =>
  request(`/api/timelines${path}`, { method, headers: body ? { 'Content-Type': 'application/json' } : {}, body });

async function request(url: string, init: RequestInit): Promise<Response> {
  let res: Response;
  try {
    res = await fetch(url, init);
  } catch {
    throw new AccountError('The account server cannot be reached.');
  }
  if (res.status === 401) throw new SignedOut('You are signed out. Sign in again to save.');
  // Saves and picture uploads are rate limited per user (Throttle in server/appsettings.json); both happen on Save.
  if (res.status === 429) {
    const seconds = Math.max(1, Number(res.headers.get('Retry-After') ?? 10));
    throw new AccountError(`You are saving too often. Try again in ${seconds} second${seconds === 1 ? '' : 's'}.`);
  }
  if (!res.ok) throw new AccountError(await problemOf(res));
  return res;
}

export const listTimelines = async () => (await (await call('GET', '/')).json()) as SavedTimeline[];

/** A saved timeline, through the loader like any other that comes in. */
export const loadTimeline = async (id: string) => parseJson(await (await call('GET', `/${id}`)).text()).doc;

/**
 * Save `doc`: as a new timeline without an id, over the saved one with it. Pictures stored inside it are uploaded
 * first and sent as links; the editor keeps its own copy as it is.
 */
export async function saveTimeline(doc: TimelineDoc, id: string | null): Promise<SavedTimeline> {
  const problem = (await limitProblem(doc)) ?? (id ? null : await fullProblem());
  if (problem) throw new AccountError(problem);
  const linked = await uploadPictures(doc);
  return (await (await call(id ? 'PUT' : 'POST', id ? `/${id}` : '/', JSON.stringify(linked))).json()) as SavedTimeline;
}

/** What the account accepts per timeline and picture (server/appsettings.json: "Limits", and "Throttle" for the upload rate). */
interface Limits {
  portraitsPerTimeline: number;
  timelineTextBytes: number;
  timelinesPerUser: number;
  uploadBytes: number;
  uploadsInProgress: number;
}

let limits: Promise<Limits | null> | null = null;
/** Null without an account server (a page opened from disk); asked again next time. */
const getLimits = () =>
  (limits ??= fetch('/api/limits')
    .then((res) => (res.ok ? (res.json() as Promise<Limits>) : null))
    .catch(() => null)
    .then((found) => {
      if (!found) limits = null;
      return found;
    }));

/** Why `doc` cannot be saved to the account as it is, in a sentence; null when it can (or no server says). */
export async function limitProblem(doc: TimelineDoc): Promise<string | null> {
  const max = await getLimits();
  if (!max) return null;
  const pictures = [...doc.events, ...doc.people].filter((entry) => isStored(entry.image)).length;
  if (pictures > max.portraitsPerTimeline)
    return `This timeline has ${pictures} stored pictures; at most ${max.portraitsPerTimeline} can be saved to your account. Remove some, or keep it as a file.`;
  const text = new Blob([JSON.stringify(withoutPictures(doc))]).size;
  if (text > max.timelineTextBytes)
    return `This timeline's text is ${formatSize(text)}; at most ${formatSize(max.timelineTextBytes)} can be saved to your account. Keep it as a file instead.`;
  return null;
}

/**
 * Why a new timeline cannot be saved: the account keeps its most already. Asked before the pictures are uploaded,
 * so a refused save leaves none behind; the server checks again (POST /api/timelines).
 */
async function fullProblem(): Promise<string | null> {
  const max = await getLimits();
  if (!max || (await listTimelines()).length < max.timelinesPerUser) return null;
  return `You have ${max.timelinesPerUser} saved timelines, the most an account can keep. Delete one in My timelines, or export this one as a file.`;
}

// ponytail: remembered for this tab only, so saving again skips pictures already sent; the server
// also answers a repeat upload with the same link.
const uploaded = new Map<string, string>();

/** `doc` with its stored pictures uploaded and replaced by their links, a few uploads at a time. */
async function uploadPictures(doc: TimelineDoc): Promise<TimelineDoc> {
  const todo = [...new Set([...doc.events, ...doc.people].map((entry) => entry.image).filter(isEmbedded))].filter((url) => !uploaded.has(url));
  if (todo.length) {
    const max = await getLimits();
    let next = 0;
    const worker = async () => {
      while (next < todo.length) {
        const url = todo[next++]!;
        uploaded.set(url, await uploadPicture(url));
      }
    };
    await Promise.all(Array.from({ length: max?.uploadsInProgress ?? 1 }, worker));
  }
  const link = <T extends { image?: string }>(entry: T): T => (isEmbedded(entry.image) ? { ...entry, image: uploaded.get(entry.image)! } : entry);
  return { ...doc, events: doc.events.map(link), people: doc.people.map(link) };
}

async function uploadPicture(dataUrl: string): Promise<string> {
  const blob = await (await fetch(dataUrl)).blob();
  const res = await request('/api/images', { method: 'POST', headers: { 'Content-Type': blob.type }, body: blob });
  return ((await res.json()) as { url: string }).url;
}

/** Rename, pin or unpin from the list. */
export const changeTimeline = async (id: string, change: { title?: string; pinned?: boolean }) =>
  (await (await call('PATCH', `/${id}`, JSON.stringify(change))).json()) as SavedTimeline;

export const deleteTimeline = async (id: string) => void (await call('DELETE', `/${id}`));
