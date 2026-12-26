// Pictures of people and agents (#878): where one is, what stands in for it, and changing it.
//
// A picture has a version. Whoever has none has no picture, and nothing is asked for: initials on a
// colour are shown. The version is in the URL, so a new picture is never hidden by the old one.
//
// Free of JSX and of `window`, so `node --test` can run it; drawing needs a browser and is passed in.

import { conversationPath, type Actor } from './chatProtocol.ts'
import { JPEG_QUALITIES, scaledSize, type JpegEncoder } from './chatFiles.ts'

/** Whose picture it is: a person, by user id, or an agent, by name. */
export type AvatarOwner = Pick<Actor, 'kind' | 'id'>

/** The longest side of a picture this page uploads. */
export const AVATAR_SIDE = 256

/** How many colours there are behind initials (`--avatar-0` and on, in tokens.css). */
export const AVATAR_COLORS = 8

/** One or two letters for a name: of its first and last word. */
export function initialsOf(name: string): string {
  const words = name.split(/[\s\-_.]+/).filter(word => word !== '')
  const letters = words.length > 1 ? [words[0], words[words.length - 1]] : words
  return letters.map(word => [...word][0].toUpperCase()).join('') || '?'
}

/** Which colour is behind someone's initials: the same one on every page and in every browser. */
export function avatarColor({ kind, id }: AvatarOwner): number {
  let hash = 0
  for (const char of `${kind}:${id}`) hash = (hash * 31 + char.codePointAt(0)!) >>> 0
  return hash % AVATAR_COLORS
}

/** Where the picture of a person or an agent is read, set and removed. */
export function avatarPath({ kind, id }: AvatarOwner): string {
  return `/api/avatars/${kind}s/${encodeURIComponent(id)}`
}

/** Where the person signed in sets and removes their own. */
export const OWN_AVATAR_PATH = '/api/avatars/me'

/** The picture to show, or null for someone who has none. */
export function avatarSrc(owner: AvatarOwner, version: string | null | undefined): string | null {
  return version ? `${avatarPath(owner)}?v=${encodeURIComponent(version)}` : null
}

/** The same in a room (#877): the chat service shows a participant's picture to the others there. */
export function roomAvatarSrc(conversationId: string, { kind, id }: AvatarOwner, version: string | null | undefined): string | null {
  return version
    ? `${conversationPath(conversationId)}/avatars/${kind}/${encodeURIComponent(id)}?v=${encodeURIComponent(version)}`
    : null
}

type Send = (url: string, init: RequestInit) => Promise<Response>

/** The version there is now, null for none; or why nothing changed, in words. */
export type AvatarChange = { ok: true; version: string | null } | { ok: false; problem: string }

function avatarProblem(httpStatus: number): string {
  switch (httpStatus) {
    case 401: return 'This browser is signed out. Reload the page to sign in.'
    case 403: return 'Only the owner can change this picture.'
    // An orchestrator from before pictures answers the same.
    case 404: return 'There is nobody here to change the picture of. Reload the page and try again.'
    case 413:
    case 422: return 'This picture was not accepted. Pick another one.'
    default: return `The picture could not be changed (HTTP ${httpStatus}).`
  }
}

/** Draws the picked file again, small, and stores it at `path`. The file itself is never sent. */
export async function uploadAvatar(path: string, file: Blob, encode: JpegEncoder, send: Send): Promise<AvatarChange> {
  const bytes = await encode(file, (width, height) => scaledSize(width, height, AVATAR_SIDE), JPEG_QUALITIES[0])
  if (!bytes) return { ok: false, problem: 'This browser cannot read that file as a picture.' }
  try {
    const response = await send(path, { method: 'PUT', headers: { 'Content-Type': 'image/jpeg' }, body: bytes as BodyInit })
    if (!response.ok) return { ok: false, problem: avatarProblem(response.status) }
    const { avatarVersion } = await response.json() as { avatarVersion: string }
    return { ok: true, version: avatarVersion }
  } catch {
    return { ok: false, problem: 'The orchestrator did not answer.' }
  }
}

export async function removeAvatar(path: string, send: Send): Promise<AvatarChange> {
  try {
    const response = await send(path, { method: 'DELETE' })
    return response.ok ? { ok: true, version: null } : { ok: false, problem: avatarProblem(response.status) }
  } catch {
    return { ok: false, problem: 'The orchestrator did not answer.' }
  }
}
