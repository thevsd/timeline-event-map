import { DocError, parseJson, slug, type ParseResult } from '../model/parse';
import type { TimelineDoc } from '../model/schema';
import { isEmbedded, isStored, isUploaded } from './images';

/**
 * Getting a timeline out of the app and back in, without a server.
 *
 * JSON is the working format. The HTML export is this very page with the timeline embedded in
 * it: one file that opens straight onto the timeline, anywhere, offline.
 */

/** Id of the element that carries an embedded timeline. */
const EMBED_ID = 'timeline-data';

/** The timeline embedded in this page, if it is an exported one. */
export function readEmbedded(): ParseResult | null {
  const element = document.getElementById(EMBED_ID);
  if (!element?.textContent) return null;
  try {
    return parseJson(element.textContent);
  } catch {
    return null;
  }
}

/** Hand the browser a file to save. */
function download(name: string, type: string, content: string): void {
  const url = URL.createObjectURL(new Blob([content], { type }));
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  document.body.appendChild(link);
  link.click();
  link.remove();
  // Give the download a moment to start before the URL is released.
  window.setTimeout(() => URL.revokeObjectURL(url), 4000);
}

export const fileNameOf = (doc: TimelineDoc, extension: string) => `${slug(doc.title)}.${extension}`;

export async function exportJson(doc: TimelineDoc): Promise<void> {
  download(fileNameOf(doc, 'json'), 'application/json', JSON.stringify(await embedPictures(doc), null, 2));
}

/** A picture uploaded to the account; null when it cannot be fetched (signed out). The browser keeps it (server/Images.cs). */
async function fetchUploaded(url: string): Promise<Blob | null> {
  try {
    const res = await fetch(url);
    return res.ok ? await res.blob() : null;
  } catch {
    return null;
  }
}

/** The pictures in `doc` uploaded to the account, each once. */
const uploadedIn = (doc: TimelineDoc) => [...new Set([...doc.events, ...doc.people].map((entry) => entry.image).filter(isUploaded))];

/** A picture uploaded to the account, as a data: URL; null when it cannot be fetched (signed out). */
async function fetchAsDataUrl(url: string): Promise<string | null> {
  const blob = await fetchUploaded(url);
  if (!blob) return null;
  try {
    return await new Promise((resolve) => {
      const reader = new FileReader();
      reader.onload = () => resolve(reader.result as string);
      reader.onerror = () => resolve(null);
      reader.readAsDataURL(blob);
    });
  } catch {
    return null;
  }
}

/**
 * `doc` with the pictures uploaded to the account put back inside it, so an exported file works anywhere.
 * One that cannot be fetched stays a link; the pictogram or initials show in its place.
 */
export async function embedPictures(doc: TimelineDoc): Promise<TimelineDoc> {
  const urls = uploadedIn(doc);
  if (!urls.length) return doc;
  const data = new Map(await Promise.all(urls.map(async (url) => [url, await fetchAsDataUrl(url)] as const)));
  const embed = <T extends { image?: string }>(entry: T): T => {
    const inline = isUploaded(entry.image) ? data.get(entry.image) : null;
    return inline ? { ...entry, image: inline } : entry;
  };
  return { ...doc, events: doc.events.map(embed), people: doc.people.map(embed) };
}

/** The document without the pictures stored in it. Linked pictures stay: they are only an address. */
export function withoutPictures(doc: TimelineDoc): TimelineDoc {
  return {
    ...doc,
    events: doc.events.map((ev) => {
      if (!isStored(ev.image)) return ev;
      const { image: _image, ...rest } = ev;
      return rest;
    }),
    people: doc.people.map((person) => {
      if (!isStored(person.image)) return person;
      const { image: _image, imageCredit: _credit, ...rest } = person;
      return rest;
    }),
  };
}

/** Export the text of the timeline only: a file small enough to hand to an AI model. */
export function exportText(doc: TimelineDoc): void {
  download(`${slug(doc.title)}-text.json`, 'application/json', JSON.stringify(withoutPictures(doc), null, 2));
}

/** What a timeline weighs as an exported file, in bytes. */
export interface Weight {
  /** The document as JSON, uploaded pictures put back inside it as an export does. */
  data: number;
  /** The same without its stored pictures. */
  text: number;
  /** Pictures the export carries: stored in the document, or uploaded and fetched back. */
  pictures: number;
  /** An exported page; null where the size of the app itself is not known (it is not one file here). */
  page: number | null;
}

const byteLength = (text: string) => new Blob([text]).size;

/** Length of a data: URL for a WebP of `bytes` (the server stores every upload as WebP). */
const webpDataUrlLength = (bytes: number) => 'data:image/webp;base64,'.length + Math.ceil(bytes / 3) * 4;

export async function weightOf(doc: TimelineDoc): Promise<Weight> {
  // The export swaps each uploaded link for the picture itself, so the file grows by the difference.
  const urls = uploadedIn(doc);
  const sizes = new Map(await Promise.all(urls.map(async (url) => [url, (await fetchUploaded(url))?.size] as const)));
  let pictures = 0;
  let growth = 0;
  for (const { image } of [...doc.events, ...doc.people]) {
    // One that cannot be fetched stays a link in the export (embedPictures), so it adds nothing.
    const size = isUploaded(image) ? sizes.get(image) : undefined;
    if (size !== undefined) growth += webpDataUrlLength(size) - image!.length;
    if (isEmbedded(image) || size !== undefined) pictures++;
  }
  const data = byteLength(JSON.stringify(doc)) + growth;
  const text = pictures ? byteLength(JSON.stringify(withoutPictures(doc))) : data;
  // A single-file build carries the app in the page; its length is the rest of an exported page.
  const packed = !import.meta.env.DEV && !document.querySelector('script[src]:not([src^="http"])');
  let app = 0;
  if (packed) for (const part of document.querySelectorAll('script:not([src]):not([type="application/json"]), style')) app += part.textContent?.length ?? 0;
  return { data, text, pictures, page: app > 100_000 ? data + app : null };
}

/** A size for people: "850 KB", "12.7 MB". */
export function formatSize(bytes: number): string {
  return bytes < 1_048_576 ? `${Math.max(1, Math.round(bytes / 1024))} KB` : `${(bytes / 1_048_576).toFixed(1)} MB`;
}

/** Text safe to place inside a <script> element: nothing in it can close the element early. */
const scriptSafe = (text: string) => text.replace(/<\/(script)/gi, '<\\/$1').replace(/<(!--)/g, '\\x3C$1');

/** Name the page carries in its head (index.html); tells this app's page from anything else a server may answer with. */
const APP_NAME = 'Timeline Event Map';

const isThisApp = (page: ParentNode) =>
  page.querySelector('#root') !== null && page.querySelector('meta[name="application-name"]')?.getAttribute('content') === APP_NAME;

/** Fetch a file's text; null if it cannot be read (as on file:// pages). */
async function fetchText(url: string): Promise<string | null> {
  try {
    const response = await fetch(url);
    return response.ok ? await response.text() : null;
  } catch {
    return null;
  }
}

/**
 * This page as the server sent it, parsed afresh. Unlike the live document it holds nothing a
 * browser extension or this session added. Null where the source cannot be read again, as on
 * a page opened from disk.
 */
async function servedPage(): Promise<HTMLElement | null> {
  if (!/^https?:$/.test(window.location.protocol)) return null;
  const source = await fetchText(window.location.href.split('#')[0]!);
  if (source == null) return null;
  const page = new DOMParser().parseFromString(source, 'text/html').documentElement;
  return isThisApp(page) ? page : null;
}

/** The live document, copied and emptied of what this session rendered into it. */
function livePage(): HTMLElement {
  const page = document.documentElement.cloneNode(true) as HTMLElement;
  page.querySelector('#root')?.replaceChildren();
  page.removeAttribute('style');
  page.querySelector('body')?.removeAttribute('style');
  return page;
}

const UNPACKABLE = 'This page’s scripts could not be read, so it cannot be exported as one file. Export as data (.json) instead.';

/**
 * Build a standalone copy of this page with `doc` embedded.
 *
 * The copy is made from the page's own source where that can be fetched (a hosted site), and
 * from the live document otherwise (a page opened from disk). A single-file build is copied as
 * it stands; scripts and styles kept in separate files are fetched and inlined. Throws DocError
 * when the page cannot be packed: the development server serves the app as loose modules.
 */
export async function buildHtml(doc: TimelineDoc): Promise<string> {
  if (import.meta.env.DEV) {
    throw new DocError(
      'The development server cannot pack the app into one file. Run “npm run build”, then “npm run preview”, and export from there. Export as data (.json) works here.',
    );
  }
  const page = (await servedPage()) ?? livePage();
  const here = window.location.href;
  page.querySelector(`#${EMBED_ID}`)?.remove();
  page.querySelector('title')!.textContent = doc.title;

  for (const script of page.querySelectorAll('script[src]')) {
    const url = new URL(script.getAttribute('src') || 'about:blank', here);
    // The app loads no script from elsewhere: such an element was added by the host or an extension.
    if (url.origin !== window.location.origin) {
      script.remove();
      continue;
    }
    const source = await fetchText(url.href);
    if (source == null) throw new DocError(UNPACKABLE);
    const inline = document.createElement('script');
    const type = script.getAttribute('type');
    if (type) inline.type = type;
    inline.textContent = scriptSafe(source);
    script.replaceWith(inline);
  }
  for (const link of page.querySelectorAll('link[rel="stylesheet"], link[rel="modulepreload"]')) {
    const url = new URL(link.getAttribute('href') || 'about:blank', here);
    // Fonts from another site stay as links; the page falls back to system fonts offline.
    if (url.origin !== window.location.origin) continue;
    if (link.getAttribute('rel') === 'modulepreload') {
      link.remove();
      continue;
    }
    const source = await fetchText(url.href);
    if (source == null) continue;
    const style = document.createElement('style');
    style.textContent = source;
    link.replaceWith(style);
  }
  // Without the app's code the file would open blank.
  const runnable = [...page.querySelectorAll('script:not([src])')].some((script) => script.getAttribute('type') !== 'application/json' && script.textContent);
  if (!runnable) throw new DocError(UNPACKABLE);

  const data = document.createElement('script');
  data.id = EMBED_ID;
  data.type = 'application/json';
  // Escaped so that no text in the timeline can end the element.
  data.textContent = JSON.stringify(doc).replace(/</g, '\\u003c');
  page.querySelector('head')!.appendChild(data);

  return `<!doctype html>\n${page.outerHTML}`;
}

/** Export the timeline as one HTML file. Throws DocError with a message for the user when it cannot. */
export async function exportHtml(doc: TimelineDoc): Promise<void> {
  download(fileNameOf(doc, 'html'), 'text/html', await buildHtml(await embedPictures(doc)));
}

/** Read a file the user picked or dropped as a timeline. Throws DocError with a readable message. */
export async function readFile(file: File): Promise<ParseResult> {
  const text = await file.text();
  // An exported page can be imported back: its timeline is in the embedded element.
  if (/^\s*<!doctype html|^\s*<html/i.test(text)) {
    const embedded = new DOMParser().parseFromString(text, 'text/html').getElementById(EMBED_ID)?.textContent;
    if (!embedded) throw new DocError('This HTML file has no timeline in it. Import a file exported from this app, or a JSON file.');
    return parseJson(embedded);
  }
  return parseJson(text);
}
