import { shortLabel, type Office, type OfficeAgent, type OfficeHit, type Point } from './officeState.ts'

const ink = '#071413'
const trim = '#36594c'
const mint = '#7ce9b9'
const amber = '#ffd179'

export function drawOffice(ctx: CanvasRenderingContext2D, office: Office, positions: ReadonlyMap<string, Point>,
  selected: string | null, time: number, flights: readonly { from: Point; to: Point; progress: number }[]) {
  const { width, height, deskTop } = office
  const hits: OfficeHit[] = []
  const rect = (x: number, y: number, w: number, h: number, color: string) => {
    ctx.fillStyle = color
    ctx.fillRect(Math.round(x), Math.round(y), w, h)
  }
  const label = (text: string, x: number, y: number, color = '#b6d7c8', center = false) => {
    ctx.fillStyle = color
    ctx.font = 'bold 7px monospace'
    ctx.textAlign = center ? 'center' : 'left'
    ctx.textBaseline = 'top'
    ctx.fillText(text, Math.round(x), Math.round(y))
  }
  const plant = (x: number, y: number) => {
    rect(x+3,y+1,2,11,'#3d9368'); rect(x,y+3,5,4,'#54aa79'); rect(x+5,y,5,5,'#77c288')
    rect(x+6,y+6,4,3,'#438a62'); rect(x+1,y+10,8,2,'#d69470'); rect(x+2,y+12,6,5,'#966052')
  }
  rect(0,0,width,height,ink)
  rect(3,4,width-6,height-8,'#172e27')
  for (let y=4; y<height-4; y+=8) {
    rect(4,y,width-8,1,'#203b30')
    for (let x=4+(y%16===4?0:8); x<width-4; x+=16) rect(x,y,1,8,'#203b30')
  }
  rect(6,6,width-12,deskTop-31,'#254237')
  rect(8,8,width-16,55,'#213830')
  // Window, sofa, espresso station, whiteboard and rack on a single back wall.
  rect(14,14,59,29,'#142e38'); rect(16,16,55,25,'#244958')
  rect(17,29,52,10,'#203946'); rect(23,22,2,2,'#a5d2bf'); rect(62,20,3,3,'#e3d694')
  rect(42,16,2,25,trim); rect(16,30,55,2,trim)
  rect(12,42,63,3,trim)
  rect(19,50,53,15,'#316e5c'); rect(17,56,57,12,'#16322d'); rect(20,58,51,8,'#4c9d7f')
  rect(38,52,2,12,'#284f43'); rect(53,52,2,12,'#284f43'); rect(22,52,8,5,'#d6a269')
  rect(82,47,48,20,'#513f37'); rect(82,47,48,4,'#a17455')
  rect(89,34,24,13,'#718d82'); rect(91,38,20,7,ink); rect(107,35,3,2,mint)
  rect(98,42,6,4,'#f3dec2'); rect(104,42,2,2,'#d6a269')
  rect(119,41,7,6,'#ad745c'); rect(120,40,5,1,'#e8caa2')
  rect(144,17,58,29,ink); rect(146,19,54,24,'#adcebc')
  for (let i=0; i<3; i++) {
    rect(151+i*11,24+i%2*7,7,4,'#438e72')
    rect(154+i*11,33,8,1,'#7e9c83')
  }
  rect(175,41,15,2,'#7e9c83')
  rect(228,16,44,51,ink); rect(230,18,40,46,'#2b4c46')
  for (let i=0; i<5; i++) {
    rect(233,22+i*8,34,6,'#142b2c')
    rect(236,24+i*8,12,1,'#376558')
    rect(259,24+i*8,2,2,(Math.floor(time/390)+i)%4 === 0 ? amber : mint)
    rect(263,24+i*8,2,2,'#327e60')
  }
  plant(133,49); plant(207,49)
  label('COFFEE LOUNGE',14,6,'#d4cfad')
  label('SERVER RACK',229,7)
  rect(8,deskTop-26,width-16,2,trim)
  label('WORKSTATIONS',12,deskTop-21,mint)
  if (!office.agents.length) label('Waiting for agents', width/2, deskTop+20,'#b6d7c8',true)

  for (const a of office.agents) {
    const { x, y } = a.desk
    const atDesk = a.mode === 'work' && Math.abs((positions.get(a.agent.agentName)?.y ?? y)-y) < 3
    rect(x-29,y-14,58,31,selected === a.agent.agentName ? '#426e59' : '#213b30')
    rect(x-26,y-9,52,15,'#6d5945'); rect(x-26,y+4,52,4,'#4c3c33')
    rect(x-25,y+8,3,8,'#463c35'); rect(x+22,y+8,3,8,'#463c35')
    if (atDesk) rect(x-13,y-17,26,17,'#336c56')
    rect(x-11,y-15,22,13,ink); rect(x-9,y-13,18,9,atDesk ? '#18483d' : '#274443')
    if (atDesk) for (let i=0;i<3;i++) {
      const phase = (Math.floor(time/240)+i*3+a.seed)%11
      rect(x-7,y-12+i*3,4+phase,1,i%2 ? '#59bfa7' : mint)
    }
    rect(x-3,y-2,6,2,trim); rect(x-5,y+3,10,2,'#9db0a1')
    rect(x-7,y+9,14,8,'#24443e')
    rect(x-24,y+20,48,11,ink)
    label(shortLabel(a.agent.displayName || a.agent.agentName,10),x,y+22,a.mode === 'away' ? '#91a49a' : a.color,true)
    hits.push({ x:x-29,y:y-16,width:58,height:48,name:a.agent.agentName })
  }

  for (const { from, to, progress: t } of flights) {
    const x = from.x + (to.x-from.x)*t, y = from.y+(to.y-from.y)*t-24*Math.sin(Math.PI*t)-13
    const dir = Math.sign(to.x-from.x) || 1
    rect(x-8*dir,y+2,2,1,'#6ec7a2')
    rect(x-3,y,8,2,mint); rect(x-2*dir,y+2,4,2,'#e9fff4'); rect(x+2*dir,y-1,3,1,'#9df5d0')
  }

  function sprite(a: OfficeAgent, x: number, y: number) {
    const moving = Math.hypot(x-a.target.x,y-a.target.y)>2
    const step = moving && Math.floor(time/115)%2 ? 2 : 0
    const typing = a.mode === 'work' && !moving && Math.floor(time/160)%2 === 1
    const sipping = a.mode === 'lounge' && !moving && (time+a.seed)%3900<620
    const local = /mlx|ollama|lm studio|local/i.test(a.agent.model ?? '')
    rect(x-8,y+5,16,3,'#152921')
    rect(x-5,y+2,4,4+step,ink); rect(x+1,y+2,4,6-step,ink)
    rect(x-7,y-8,14,11,ink); rect(x-6,y-7,12,9,a.color)
    rect(x-4,y-16,8,8,ink); rect(x-5,y-14,10,5,ink)
    rect(x-3,y-13,6,5,'#ebc4a5'); rect(x-3,y-12,1,1,ink); rect(x+2,y-12,1,1,ink)
    rect(x-4,y-15,8,2,['#3b2c32','#714b37','#bbc9b9'][a.seed%3])
    rect(x+2,y-6,3,3,local ? '#0c5947' : '#25384b')
    if (typing) rect(x-8,y-4,3,2,'#ebc4a5')
    if (sipping) {
      rect(x+6,y-7,4,4,'#f5e8cb'); rect(x+9,y-6,2,2,'#f5e8cb'); rect(x+7,y-10,1,2,'#94bbad')
    } else if (a.mode === 'lounge' && !moving && (time+a.seed)%11000<480) {
      label('z',x+7,y-20)
    }
  }
  const drawn = office.agents.map(a => ({ a, p: positions.get(a.agent.agentName) ?? a.target })).sort((a,b) => a.p.y-b.p.y)
  for (const {a,p:{x,y}} of drawn) {
    if (a.mode === 'away') {
      rect(x-2,y+10,4,4,'#8b6c60')
    } else {
      if (selected === a.agent.agentName) rect(x-9,y+8,18,2,mint)
      sprite(a,x,y)
      hits.push({ x:x-10,y:y-18,width:20,height:28,name:a.agent.agentName })
    }
  }
  for (const {a,p:{x,y}} of drawn) {
    if (a.mode === 'work') {
      const text = shortLabel(a.task, 14)
      const w = Math.ceil(Array.from(text).length*4.3)+8
      const left = Math.max(4,Math.min(width-w-4,Math.round(x-w/2)))
      rect(left,y-34,w,12,trim); rect(left+1,y-33,w-2,10,ink); rect(x-1,y-22,3,2,trim)
      label(text,left+4,y-32)
    }
  }
  for (const {a,p:{x,y}} of drawn) {
    if (!a.gate) continue
    const top = Math.round(y-(a.mode === 'work' ? 47 : 35) - 2*Math.sin(time/180))
    rect(x-6,top+1,12,11,amber); rect(x-5,top,10,13,amber)
    rect(x-1,top+3,2,5,ink); rect(x-1,top+9,2,1,ink)
    hits.push({x:x-8,y:top-2,width:16,height:17,name:a.agent.agentName,gate:a.gate})
  }
  return hits
}
