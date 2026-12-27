import { bubbleSlot, project, shortLabel, type Office, type OfficeAgent, type OfficeHit, type Point } from './officeState.ts'

const ink = '#101326'
const mint = '#75ffe0'
const amber = '#ffca62'
const cream = '#ffebcc'

export function drawOffice(ctx: CanvasRenderingContext2D, office: Office, positions: ReadonlyMap<string, Point>,
  selected: string | null, time: number, flights: readonly { from: Point; to: Point; progress: number }[]) {
  const { columns, rows, loungeWidth } = office
  const hits: OfficeHit[] = []
  const occupied: OfficeHit[] = []
  const at = (ix: number, iy: number) => project(ix, iy, rows)
  const rect = (x: number, y: number, w: number, h: number, color: string) => {
    ctx.fillStyle = color
    ctx.fillRect(Math.round(x), Math.round(y), w, h)
  }
  function polygon(color: string, ...points: Point[]) {
    ctx.fillStyle = color
    ctx.beginPath()
    for (const p of points) ctx.lineTo(p.x,p.y)
    ctx.closePath()
    ctx.fill()
  }
  function tile(x: number, y: number, w: number, h: number, color: string) {
    polygon(color, {x:x-w,y}, {x,y:y-h}, {x:x+w,y}, {x,y:y+h})
  }
  function label(text: string, x: number, y: number, color: string, size = 9, width = 55) {
    ctx.fillStyle = color
    ctx.font = 'bold '+size+'px monospace'
    ctx.textAlign = 'center'
    ctx.textBaseline = 'middle'
    ctx.fillText(text, x, y, width)
  }
  function plant(x: number, y: number) {
    tile(x,y,12,5,'#141b3555')
    rect(x-5,y-10,10,10,'#bc6657'); rect(x-5,y-10,4,9,'#ee9669'); rect(x-6,y-11,12,3,'#ffc574')
    rect(x-1,y-24,2,14,'#48a588')
    for (const sign of [-1,1]) {
      rect(x+sign*5-3,y-19+sign*2,7,6,'#168071')
      rect(x+sign*7-3,y-22+sign*2,6,5,'#49d092')
    }
    rect(x-3,y-29,6,8,'#88e59c')
  }
  function mug(x: number, y: number) {
    rect(x,y,6,6,cream); rect(x+6,y+1,2,3,cream); rect(x+1,y,4,2,'#704639')
    for (let i=0;i<3;i++) rect(x+2+Math.sin(time/250+i)*2,y-3-i*3,2,2,'#fff5d999')
  }

  // Slab, staggered tile inlays and a bordered lounge rug.
  const end = columns + loungeWidth
  const left = at(0,rows), right = at(end,0), front = at(end,rows)
  const down = (p: Point) => ({ x:p.x, y:p.y+13 })
  polygon('#293558',left,front,down(front),down(left))
  polygon('#1d2542',front,right,down(right),down(front))
  polygon('#536081',at(0,0),right,front,left)
  for (let i=0; i<end*2; i++) for (let j=0; j<rows*2; j++) {
    const far = Math.min(end,(i+1)/2)
    polygon((i+j)%2 ? '#454e6e' : '#424b69',at(i/2,j/2),at(far,j/2),at(far,(j+1)/2),at(i/2,(j+1)/2))
    const p = at(i/2,j/2)
    rect(p.x,p.y,2,1,'#79809a')
  }
  for (const [inset,color] of [[0.12,'#773e5b'],[0.17,'#f6a579'],[0.2,'#ab5865']] as const) {
    const r = loungeWidth-inset, b = rows-inset
    polygon(color,at(inset,inset),at(r,inset),at(r,b),at(inset,b))
  }
  for (let i=0.4;i<rows-0.25;i+=0.28) {
    const p = at(loungeWidth-0.32,i)
    tile(p.x,p.y,5,3,'#ea9178')
  }

  // Wall-local coordinates follow each projection axis, keeping the skyline and sign in perspective.
  const corner = at(0,0)
  for (const side of [-1,1]) {
    const length = (side === 1 ? end : rows)*66
    ctx.save()
    ctx.transform(side,40/66,0,1,corner.x,corner.y)
    rect(0,-77,length,77,side === 1 ? '#343356' : '#46446a')
    rect(0,-79,length,4,'#8685ac'); rect(0,-7,length,7,'#242644')
    rect(0,-9,length,2,'#ed9994')
    for (let x=6; x+55<length; x+=66) {
      if (side === 1 && x === 6) {
        rect(x,-65,56,30,ink); rect(x+3,-62,50,24,'#204457')
        for (const offset of [-5,0,5]) {
          rect(x+5,-51+offset,3,3,mint)
          rect(x+8,-50+offset*0.6,3,2,mint)
        }
        rect(x+10,-51,6,3,mint)
        label('Phleet',x+35,-49,mint,10)
      } else if (side === 1 && x === 72) {
        rect(x,-66,55,38,'#262941'); rect(x+2,-64,51,34,'#d0ddde')
        for (let i=0;i<4;i++) {
          rect(x+6+i*11,-60,8,2,'#76859b')
          rect(x+6+i*11,-55+i%2*6,8,7,[amber,'#6cd0ac','#eb7887','#778ef1'][i])
        }
      } else {
        rect(x-3,-71,61,54,'#ffbbb415')
        rect(x,-68,55,47,ink)
        for (let i=0;i<5;i++) rect(x+2,-66+i*8,51,9,['#494282','#7160aa','#b071ad','#eb869e','#ffb17e'][i])
        for (let i=0;i<8;i++) {
          const h = 6+(i*13+x)%17
          rect(x+3+i*6,-23-h,7,h,'#303359')
          rect(x+4+i*6,-21-h,2,3,i%3 ? '#a894dd' : amber)
        }
        rect(x+26,-67,3,44,ink); rect(x-2,-22,59,4,'#daa48c')
        rect(x+10,-61,2,2,cream)
      }
    }
    ctx.restore()
  }
  const objects: { depth: number; paint: () => void }[] = []
  function prop(ix: number, iy: number, draw: (x: number, y: number) => void) {
    const p = at(ix,iy)
    objects.push({ depth:p.y, paint:() => draw(p.x,p.y) })
  }
  prop(end-0.27,0.14,(x,y) => {
    rect(x-12,y-54,24,54,ink); rect(x+10,y-52,5,50,'#596586')
    for (let i=0;i<6;i++) {
      rect(x-10,y-50+i*8,18,6,'#2e3c5c')
      rect(x-8,y-48+i*8,8,1,'#7785a4')
      rect(x+4,y-48+i*8,2,2,(Math.floor(time/420)+i)%4 ? mint : amber)
    }
  })
  prop(0.23,rows-0.2,plant)
  prop(loungeWidth-0.12,0.18,plant)
  prop(0.21,0.55,(x,y) => {
    ctx.save()
    ctx.transform(1,-0.6,0,1,x,y)
    rect(-27,-18,54,20,'#673e47')
    rect(-26,-16,52,16,'#935653')
    for (let i=-24;i<26;i+=13) rect(i,-15,11,13,'#76454c')
    rect(-27,-20,54,5,'#f0b479')
    rect(-21,-39,25,19,'#b7bbc9'); rect(-18,-34,19,12,ink)
    rect(-14,-34,2,6,'#d6ae89'); rect(-2,-37,3,2,mint)
    mug(-15,-26); mug(12,-25)
    ctx.restore()
  })
  prop(0.25,rows/2,(x,y) => {
    ctx.save()
    ctx.transform(1,-0.6,0,1,x,y)
    rect(-32,-26,64,31,'#143a4d')
    for (let i=-30;i<30;i+=20) rect(i,-25,19,17,'#37928d')
    rect(-23,-19,10,10,amber); rect(12,-21,10,12,'#f59484')
    ctx.transform(1,0,1,1.2,0,-9)
    for (let i=-30;i<30;i+=20) rect(i,0,19,11,'#62c3af')
    ctx.restore()
    ctx.save()
    ctx.transform(1,-0.6,0,1,x+11,y+0.6)
    rect(-31,2,62,8,'#1c545e')
    rect(-33,-4,6,14,'#26777a'); rect(26,-4,6,14,'#26777a')
    ctx.restore()
  })
  prop(0.65,rows-0.53,(x,y) => {
    rect(x-2,y-12,4,13,ink); tile(x,y-10,18,10,'#85555c'); tile(x,y-13,18,10,'#ffbd86')
    mug(x-3,y-20)
  })

  function desk(a: OfficeAgent) {
    const { x,y } = a.desk
    const name = a.agent.agentName
    const active = a.mode === 'work' || a.gate
    const light = a.gate ? amber : a.color
    tile(x,y+8,32,17,selected === name ? '#89f7d1' : '#1a203d99')
    for (const dx of [-23,0,23]) rect(x+dx-2,y+1,4,dx ? 10 : 16,'#302139')
    tile(x,y+3,29,14,'#784451'); tile(x,y,29,14,'#eaa779')
    tile(x,y-2,27,12,'#f4bb89')
    hits.push({ x:x-29,y:y-15,width:58,height:32,diamond:true,name,kind:'desk' })
    rect(x-24,y-6,13,14,'#282944'); rect(x-23,y-5,11,9,'#586081')
    hits.push({ x:x-24,y:y-6,width:13,height:14,name,kind:'desk' })
    tile(x-4,y+2,10,4,ink); tile(x-4,y+1,8,3,'#8995ae')
    rect(x+7,y-11,3,12,ink)
    ctx.save()
    ctx.transform(1,0.4,0,1,x-4,y-28)
    if (active) {
      rect(-4,-4,32,25,light+'22')
      rect(-2,-2,28,21,light+'55')
    }
    rect(0,0,24,17,ink); rect(2,2,20,12,active ? '#193147' : '#303650')
    if (active) {
      for (let i=0;i<4;i++) {
        const line = (Math.floor(time/260)+a.seed+i)%9
        rect(4,3+i*3,4+line,1,i%2 ? light : cream)
      }
      if (a.gate) rect(18,10,2,3,Math.sin(time/160)>0 ? cream : amber)
    } else {
      rect(11+7*Math.sin(time/850+a.seed),7+4*Math.cos(time/500+a.seed),2,2,'#96a9ce')
    }
    ctx.restore()
    hits.push({ x:x-4,y:y-28,width:24,height:17,slope:0.4,name,kind:'monitor' })
    occupied.push({ x:x-29,y:y-30,width:58,height:48,name })
    const plate: OfficeHit = { x:x-29,y:y+19,width:58,height:12,name,kind:'plate' }
    rect(plate.x,plate.y,58,12,ink)
    rect(plate.x,plate.y,2,12,selected === name ? mint : light)
    label(shortLabel(a.agent.displayName || name,10),x+1,y+25,a.mode === 'away' ? '#939ab6' : light)
    hits.push(plate)
    occupied.push(plate)
  }

  function sprite(a: OfficeAgent, p: Point) {
    const { x,y } = p
    const moving = Math.hypot(x-a.target.x,y-a.target.y)>1
    const step = moving && Math.floor(time/120)%2 ? 2 : 0
    const hair = ['#402b40','#934e46','#554081','#ffcf81','#242238'][a.seed%5]
    const skin = ['#ffcc9a','#d88a68','#a66352'][a.seed%3]
    tile(x,y+6,10,4,selected === a.agent.agentName ? mint : '#15173188')
    rect(x-5,y+1,4,5+step,ink); rect(x+1,y+1,4,6-step,ink)
    rect(x-7,y-9,14,12,ink); rect(x-6,y-8,12,10,a.color); rect(x-6,y-6,3,8,'#25295455')
    rect(x-6,y-20,12,12,ink); rect(x-5,y-18,10,9,skin)
    rect(x-6,y-21,12,5,hair); rect(x-7,y-19,4,8,hair); rect(x-4,y-23,8,3,hair)
    rect(x-1,y-15,2,2,ink); rect(x+4,y-15,1,2,ink)
    if (a.seed%2) rect(x-7,y-16,3,5,amber)
    rect(x-2,y-6,4,2,cream)
    if (!moving && a.mode === 'work') {
      rect(x+5,y-5-Math.floor(time/155)%2*2,6,4,skin)
    } else if (!moving) {
      const sip = (time+a.seed)%4000<800
      rect(x+4,y-(sip ? 12 : 6),5,5,cream); rect(x+5,y-(sip ? 12 : 6),3,1,hair)
    }
    const hit: OfficeHit = { x:x-8,y:y-23,width:18,height:31,name:a.agent.agentName,kind:'sprite' }
    hits.push(hit)
    occupied.push(hit)
  }

  for (const a of office.agents) {
    objects.push({depth:a.desk.y,paint:() => desk(a)})
    const p = positions.get(a.agent.agentName) ?? a.target
    if (a.mode !== 'away') objects.push({depth:p.y,paint:() => sprite(a,p)})
  }
  for (const object of objects.sort((a,b) => a.depth-b.depth)) object.paint()
  for (const {from,to,progress} of flights) {
    for (let i=4;i>=0;i--) {
      const t = Math.max(0,progress-i*0.025)
      const x = from.x+(to.x-from.x)*t, y = from.y+(to.y-from.y)*t-44*Math.sin(Math.PI*t)-16
      rect(x-4,y-4,8,8,'#75ffe033'); rect(x-2,y-2,4,4,i ? mint : cream)
    }
  }
  for (const a of office.agents) {
    if (!a.gate && a.mode !== 'work') continue
    const slot = bubbleSlot(a,occupied)
    if (!slot) continue
    occupied.push(slot)
    hits.push(slot)
    const { x,y,width } = slot
    const top = y+1+(a.gate ? Math.round(Math.sin(time/180)) : 0)
    const color = a.gate ? amber : a.color
    rect(x,top,width,13,color); rect(x+width/2-2,top+13,4,2,color)
    if (!a.gate) rect(x+1,top+1,width-2,11,ink)
    label(a.gate ? '!' : shortLabel(a.task.split(/[: (]/)[0],8),x+width/2,top+7,a.gate ? ink : cream,a.gate ? 12 : 9,48)
  }
  return hits
}
