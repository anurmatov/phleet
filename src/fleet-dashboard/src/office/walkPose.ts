import { entrance, type Floor } from './walkLayout.ts'

export const poseKey = 'phleet.office.pose.v1'
export const spawn = { x: 0, z: entrance - 0.65, yaw: 0, pitch: -0.04, night: false }

export function restorePose(floor: Floor, saved: string | null) {
  try {
    const { x, z, yaw, pitch, night } = JSON.parse(saved ?? 'null')
    if ([x, z, yaw, pitch].every(Number.isFinite) && Math.abs(pitch) <= 1.35 && typeof night === 'boolean') {
      return floor.clear({ x, z }) ? { x, z, yaw, pitch, night } : { ...spawn, night }
    }
  } catch { /* Invalid or empty storage. */ }
  return { ...spawn }
}

export function readPose() {
  try { return localStorage.getItem(poseKey) } catch { return null }
}

export function savePose(pose: typeof spawn) {
  try { localStorage.setItem(poseKey, JSON.stringify(pose)) } catch { /* Storage may be disabled. */ }
}
