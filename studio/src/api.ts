// Studio talks only to its own origin: /studio/api (session), /meta/v1 (Meta API) and /studio/api/proxy/* (public
// APIs as service_role). The session cookie is HttpOnly; every request carries the CSRF header the server requires.

export const STUDIO_HEADER = "X-PublishIt-Studio";

export class ApiError extends Error {
  constructor(
    public status: number,
    public code: string,
    message: string,
    public details?: string | null,
    public hint?: string | null,
  ) {
    super(message);
  }
}

/** Fired on any 401, so the app can show the login screen. */
export const UNAUTHORIZED_EVENT = "publishit:unauthorized";

export interface RawResponse<T> {
  data: T;
  headers: Headers;
  status: number;
}

export interface RequestOptions {
  headers?: Record<string, string>;
  /** Send this body as is (a File/Blob for uploads) instead of JSON. */
  rawBody?: BodyInit;
}

export async function request<T>(method: string, path: string, body?: unknown, options: RequestOptions = {}): Promise<RawResponse<T>> {
  const headers: Record<string, string> = { [STUDIO_HEADER]: "1", ...options.headers };
  let payload: BodyInit | undefined = options.rawBody;
  if (payload === undefined && body !== undefined) {
    headers["Content-Type"] = "application/json";
    payload = JSON.stringify(body);
  }

  const res = await fetch(path, { method, headers, body: payload, credentials: "same-origin" });
  const text = await res.text();
  let json: unknown = undefined;
  if (text.length > 0) {
    try {
      json = JSON.parse(text);
    } catch {
      json = text;
    }
  }

  if (!res.ok) {
    if (res.status === 401) window.dispatchEvent(new Event(UNAUTHORIZED_EVENT));
    const e = (json ?? {}) as { code?: string; message?: string; details?: string; hint?: string; error?: string };
    throw new ApiError(res.status, e.code ?? String(res.status), e.message ?? e.error ?? res.statusText, e.details, e.hint);
  }
  return { data: json as T, headers: res.headers, status: res.status };
}

export const api = {
  get: <T>(path: string, headers?: Record<string, string>) => request<T>("GET", path, undefined, { headers }).then((r) => r.data),
  post: <T>(path: string, body?: unknown, headers?: Record<string, string>) =>
    request<T>("POST", path, body, { headers }).then((r) => r.data),
  patch: <T>(path: string, body?: unknown, headers?: Record<string, string>) =>
    request<T>("PATCH", path, body, { headers }).then((r) => r.data),
  put: <T>(path: string, body?: unknown) => request<T>("PUT", path, body).then((r) => r.data),
  del: <T = void>(path: string, body?: unknown, headers?: Record<string, string>) =>
    request<T>("DELETE", path, body, { headers }).then((r) => r.data),
};

/** Paths of the public APIs through the Studio proxy (runs as service_role on the server). */
export const proxy = {
  rest: (path: string) => `/studio/api/proxy/rest/v1/${path}`,
  auth: (path: string) => `/studio/api/proxy/auth/v1/${path}`,
  storage: (path: string) => `/studio/api/proxy/storage/v1/${path}`,
};

export const meta = (path: string) => `/meta/v1/${path}`;

/** Encodes each segment of a path like "folder/sub file.png" but keeps the slashes. */
export function encodePath(path: string): string {
  return path.split("/").map(encodeURIComponent).join("/");
}

export function errorMessage(e: unknown): string {
  if (e instanceof ApiError) return e.hint ? `${e.message} (${e.hint})` : e.message;
  if (e instanceof Error) return e.message;
  return String(e);
}
