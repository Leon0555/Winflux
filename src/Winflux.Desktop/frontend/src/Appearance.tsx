import type {ReactNode} from 'react'
import {useIsPresent} from 'motion/react'
import {motion,slide} from '@serein/motion'
import {useSerein} from '@serein/ui'

// Two seamless ribbons drift at different speeds. This is a status ornament,
// not a chart of traffic or latency.
function ribbon(i:number){
 const height=35-i*3.5, phase=i*7
 const wave=`c55 ${-height} 65 ${-height} 110 0s55 ${height} 110 0`
 return `M${-80+phase} 56${wave.repeat(5)}`
}
export function Graphic(){
 return <div aria-hidden="true" className="graphic">
   {[0,1].map(layer=><svg key={layer} viewBox="0 0 880 112" fill="none" stroke="currentColor">
     <g>{[0,1,2,3,4,5].map(i=><path key={i} d={ribbon(i)} strokeWidth={i?1:1.7} opacity={i ? .24 : .8}/>)}</g>
   </svg>)}
 </div>
}

// The selected surface moves between buttons. Page contents never change width.
export function Selection(){
 const {ms,reduce:quiet}=useSerein()
 return <motion.span className="selection" aria-hidden layoutId={quiet?undefined:'selected-page'}
   transition={slide(ms)}/>
}


// Match the Atelier page curve. Animate the row's height, never the text scale.
export function Entry({kind,pending,branch,children}:{
 kind:'rule'|'proxy';pending?:boolean;branch?:boolean;children:ReactNode
}){
 const present=useIsPresent()
 const {ms}=useSerein()
 const fold=branch&&ms>0
 return <motion.div className={kind} data-branch={branch||undefined} data-pending={pending} inert={!present}
   initial={!ms?false:fold?{opacity:0,height:0}:{opacity:0,y:7}}
   animate={fold?{opacity:1,height:'auto',y:0}:{opacity:1,y:0,height:'auto'}}
   exit={fold?{opacity:0,height:0}:{opacity:0}}
   transition={{duration:ms/1000*(present||fold?1:.55),ease:[.2,.75,.23,1]}}>
   {children}
 </motion.div>
}
