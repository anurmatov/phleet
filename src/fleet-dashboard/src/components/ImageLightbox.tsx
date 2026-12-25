import { useCallback, useEffect, useLayoutEffect, useRef, useState, type PointerEvent } from 'react'
import { attachmentContentPath, type AttachmentRef } from '../chatProtocol'
import { sizeLabel } from '../chatFiles'
import Icon from './Icon'

export type LightboxImage = AttachmentRef & { width: number; height: number }

const zoomStep = 1.5
const maxZoom = 4

export default function ImageLightbox({ images, initialIndex, opener, onClose }: {
  images: LightboxImage[]; initialIndex: number; opener: HTMLButtonElement; onClose: () => void
}) {
  const dialog = useRef<HTMLDialogElement>(null)
  const close = useRef<HTMLButtonElement>(null)
  const stage = useRef<HTMLDivElement>(null)
  const picture = useRef<HTMLImageElement>(null)
  const anchor = useRef<{ x: number; y: number; px: number; py: number } | null>(null)
  const drag = useRef<{ pointer: number; x: number; y: number; left: number; top: number } | null>(null)
  const [index, setIndex] = useState(initialIndex)
  const [zoom, setZoom] = useState<number | null>(null)
  const [viewport, setViewport] = useState({ width: 0, height: 0 })
  const [failed, setFailed] = useState(false)
  const file = images[index]
  const name = file.fileName || 'Picture'
  const href = attachmentContentPath(file.attachmentId)
  const fit = Math.min(1, (viewport.width || file.width) / file.width, (viewport.height || file.height) / file.height)
  const scale = Math.max(fit, zoom ?? fit)
  const fitted = scale === fit

  useLayoutEffect(() => {
    const box = dialog.current!
    const area = stage.current!
    box.showModal()
    close.current?.focus()
    const measure = () => setViewport({ width: area.clientWidth, height: area.clientHeight })
    measure()
    const observer = new ResizeObserver(measure)
    observer.observe(area)
    return () => {
      observer.disconnect()
      box.close()
      opener.focus({ preventScroll: true })
    }
  }, [opener])

  // Zoom about the cursor for a wheel gesture, or the center of the viewport for the toolbar.
  const changeZoom = useCallback((next: number | null, x?: number, y?: number) => {
    const target = next === null || next <= fit + 1e-8 ? null : Math.min(maxZoom, next)
    if (failed || target === zoom) return
    const imageBox = picture.current?.getBoundingClientRect()
    const area = stage.current?.getBoundingClientRect()
    if (imageBox && area) {
      const pointX = x ?? area.left + area.width / 2
      const pointY = y ?? area.top + area.height / 2
      anchor.current = {
        x: (pointX - imageBox.left) / imageBox.width,
        y: (pointY - imageBox.top) / imageBox.height,
        px: pointX,
        py: pointY,
      }
    }
    setZoom(target)
  }, [failed, fit, zoom])

  useLayoutEffect(() => {
    const point = anchor.current
    anchor.current = null
    const area = stage.current
    const box = picture.current?.getBoundingClientRect()
    if (point && area && box) {
      area.scrollLeft += box.left + box.width * point.x - point.px
      area.scrollTop += box.top + box.height * point.y - point.py
    }
  }, [scale, index])

  useEffect(() => {
    const area = stage.current!
    const wheel = (event: WheelEvent) => {
      event.preventDefault()
      if (event.deltaY !== 0 && !failed) {
        changeZoom(scale * (event.deltaY < 0 ? zoomStep : 1 / zoomStep), event.clientX, event.clientY)
      }
    }
    area.addEventListener('wheel', wheel, { passive: false })
    return () => area.removeEventListener('wheel', wheel)
  }, [changeZoom, failed, scale])

  function move(direction: number) {
    const next = index + direction
    if (next < 0 || next >= images.length) return
    anchor.current = null
    drag.current = null
    stage.current?.scrollTo(0, 0)
    setZoom(null)
    setFailed(false)
    setIndex(next)
  }

  function startPan(event: PointerEvent<HTMLDivElement>) {
    if (fitted || event.button !== 0 || event.target !== picture.current) return
    const area = event.currentTarget
    drag.current = { pointer: event.pointerId, x: event.clientX, y: event.clientY, left: area.scrollLeft, top: area.scrollTop }
    picture.current?.setPointerCapture(event.pointerId)
  }

  return <dialog ref={dialog} className="chat-lightbox" aria-modal="true" aria-label="Image viewer"
    onCancel={e => { e.preventDefault(); onClose() }}
    onKeyDown={e => {
      const action = e.key === 'ArrowLeft' ? () => move(-1)
        : e.key === 'ArrowRight' ? () => move(1)
        : e.key === '+' || e.key === '=' ? () => changeZoom(scale * zoomStep)
        : e.key === '-' ? () => changeZoom(scale / zoomStep)
        : e.key === '0' ? () => changeZoom(null) : null
      if (action) { e.preventDefault(); action() }
    }}>
    <div className="chat-lightbox-bar">
      <div className="chat-lightbox-name" aria-live="polite">
        <span title={name}>{name}</span>
        {file.contentType === 'image/gif' && <small className="chat-lightbox-gif">GIF</small>}
        {file.byteSize !== null && <small>{sizeLabel(file.byteSize)}</small>}
      </div>
      <div className="chat-lightbox-tools">
        {images.length > 1 && <>
          <button type="button" className="icon-btn" aria-label="Previous image" title="Previous image" aria-disabled={index === 0} onClick={() => move(-1)}><Icon name="chevronLeft" /></button>
          <span aria-live="polite">{index + 1} / {images.length}</span>
          <button type="button" className="icon-btn" aria-label="Next image" title="Next image" aria-disabled={index === images.length - 1} onClick={() => move(1)}><Icon name="chevronRight" /></button>
        </>}
        <button type="button" className="icon-btn" aria-label="Zoom out" title="Zoom out (−)" aria-disabled={fitted || failed} onClick={() => changeZoom(scale / zoomStep)}>−</button>
        <button type="button" className="icon-btn" aria-label="Zoom in" title="Zoom in (+)" aria-disabled={scale >= maxZoom || failed} onClick={() => changeZoom(scale * zoomStep)}><Icon name="plus" /></button>
        <button type="button" className="icon-btn chat-lightbox-fit" disabled={failed}
          aria-label={fitted && fit < 1 ? 'Actual size' : 'Fit image'} title="Fit image (0) or show actual size"
          onClick={() => changeZoom(fitted && fit < 1 ? 1 : null)}>
          {fitted ? 'Fit' : `${Math.round(scale * 100)}%`}
        </button>
        <a className="icon-btn" href={href} download={file.fileName || true} aria-label={`Download ${name}`} title="Download"><Icon name="download" /></a>
        <button ref={close} type="button" className="icon-btn" aria-label="Close image viewer" title="Close (Escape)" onClick={onClose}><Icon name="close" /></button>
      </div>
    </div>
    <div ref={stage} className={`chat-lightbox-stage${fitted ? '' : ' chat-lightbox-stage--zoomed'}`}
      onClick={e => { if (e.target === e.currentTarget || e.target === e.currentTarget.firstElementChild) onClose() }}
      onPointerDown={startPan} onLostPointerCapture={() => { drag.current = null }}
      onPointerMove={e => {
        const pan = drag.current
        if (!pan || pan.pointer !== e.pointerId) return
        e.currentTarget.scrollLeft = pan.left + pan.x - e.clientX
        e.currentTarget.scrollTop = pan.top + pan.y - e.clientY
      }}>
      <div className="chat-lightbox-canvas">
        {failed ? <p role="status">{name} is no longer available</p> : <img key={file.attachmentId} ref={picture} src={href} alt={name}
          draggable={false} style={{ width: file.width * scale, height: file.height * scale }}
          onError={() => setFailed(true)} onDoubleClick={e => changeZoom(fitted ? Math.max(1, fit * 2) : null, e.clientX, e.clientY)} />}
      </div>
    </div>
  </dialog>
}
