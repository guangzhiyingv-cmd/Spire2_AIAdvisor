from collections import Counter
from dataclasses import dataclass,field
import hashlib
import json
from pathlib import Path

from spire.schema import ActionCol as A, CardCol as C, OptionCol as O, G,Kind,OptionKind,Table,Verb,Zone

def read(path):return json.loads(Path(path).read_text(encoding='utf-8-sig'))
def sha(path):
    with open(path,'rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()

@dataclass
class Offer:
    number:int
    act:int
    floor:int
    room:str
    position:int
    first_step:int
    version:int=1
    views:list=field(default_factory=list)
    current:dict=field(default_factory=dict)
    picked:dict=field(default_factory=dict)
    reason:str=''
    resolved:bool=False
    reroll:bool=False

class Tracker:
    def __init__(self,categories):
        self.cat=categories;self.groups={};self.pending=None;self.active=None;self.audit=Counter();self.unopened=set()
        self.act=0;self.floor=0;self.room=None;self.stacks=[];self.next_set=0
        self.map_node=None;self.event_at_node=False

    def label(self,category,index):
        ids=self.cat[category]['entries'];index=int(index)
        if index<2 or index>=len(ids):raise ValueError(f'unresolved {category} id {index}')
        return ids[index]

    def observe(self,f,choice):
        g=f.gvals;kind=Kind(g[G.KIND]);self.act=int(g[G.ACT_INDEX])+1;self.floor=int(g[G.TOTAL_FLOOR])
        map_node=(self.act,self.floor,int(g[G.CUR_ROW]),int(g[G.CUR_COL]))
        if map_node!=self.map_node:
            self.map_node=map_node;self.event_at_node=False
        if kind==Kind.EVENT or g[G.EVENT_ID]:self.event_at_node=True
        room_key=(*map_node,int(g[G.ROOM_TYPE]))
        if room_key!=self.room:
            self.stacks=[];self.pending=None;self.active=None;self.room=room_key
        if kind not in (Kind.REWARD,Kind.CARD_REWARD):
            # The native reward selector can forward nested deck selection callbacks before
            # returning to its own card offer. They contribute no reward-card candidates.
            if kind in (Kind.CARD_SELECT,Kind.BUNDLE,Kind.CONFIRM):return
            self.pending=None;self.active=None;return
        room=self.label('enum:RoomType',g[G.ROOM_TYPE])
        # Positive evidence: the same natural combat room just paid its win rewards. Ordinary
        # event fights, card generation, shops, and non-combat rewards fail this conjunction.
        standard=room in ('Monster','Elite','Boss') and g[G.LAST_WON_TOTAL_FLOOR]==self.floor and not self.event_at_node and not g[G.IN_COMBAT]
        a=f.actions[choice];verb=Verb(a[A.VERB])
        if kind==Kind.REWARD:
            self.pending=None;self.active=None
            options=f.table(Table.OPTIONS)
            signature=frozenset((int(o[O.SEAT]),int(o[O.POS]),int(o[O.KEY_ID])) for o in options if o[O.KIND]==OptionKind.REWARD_ITEM)
            # A completed slot is hidden but its original POS in RewardsSet.Rewards stays stable.
            # Nested reward sets start a new identity and proceeding pops that set.
            parent=next((i for i in range(len(self.stacks)-1,-1,-1) if signature<=self.stacks[i][1]),None)
            if parent is None:
                self.next_set+=1;self.stacks.append((self.next_set,signature))
            else:self.stacks=self.stacks[:parent+1]
            set_id=self.stacks[-1][0]
            def key(o):return self.act,self.floor,room,set_id,int(o[O.SEAT]),int(o[O.POS])
            if standard:
                for o in options:
                    if o[O.KIND]==OptionKind.REWARD_ITEM and self.label('enum:RewardType',o[O.KEY_ID])=='Card':
                        identity=key(o)
                        if identity not in self.groups:self.unopened.add(identity)
            if verb==Verb.CHOOSE_OPTION and a[A.SRC_TABLE]==Table.OPTIONS:
                o=options[a[A.SRC_ROW]]
                if o[O.KIND]==OptionKind.REWARD_ITEM and self.label('enum:RewardType',o[O.KEY_ID])=='Card' and standard:
                    self.pending=key(o)
            if verb==Verb.PROCEED:self.stacks.pop()
            return
        key=self.pending or self.active;self.pending=None
        if not standard or key is None or key[:3]!=(self.act,self.floor,room):
            reason='excluded_event_node_card_reward_screen' if self.event_at_node else 'excluded_card_reward_screen_without_normal_combat_parent'
            self.audit[reason]+=1;self.active=None;return
        self.active=key;self.unopened.discard(key)
        if key not in self.groups:
            self.groups[key]=Offer(len(self.groups)+1,self.act,self.floor,room,key[-1],int(f.step_id))
        offer=self.groups[key]
        cards=f.table(Table.CARDS);rows={}
        for ai,act in enumerate(f.actions):
            if act[A.VERB]!=Verb.PICK_OFFER_CARD:continue
            assert act[A.SRC_TABLE]==Table.CARDS
            card=cards[act[A.SRC_ROW]];assert card[C.ZONE]==Zone.OFFER
            cid=self.label('card',card[C.CARD_ID]);rows[ai]=(int(card[C.POS]),cid,int(card[C.UPGRADE_LEVEL]))
        if not rows:
            self.audit['empty_offer_screens']+=1;offer.reason='empty_offer';return
        if offer.reroll:
            offer.version+=1;offer.reroll=False
        for ai,(slot,cid,up) in rows.items():
            offer.current.setdefault(cid,(slot,up));offer.views.append((int(f.step_id),offer.version,ai,slot,cid,up,int(ai==choice)))
        if choice in rows:
            slot,cid,up=rows[choice];offer.picked[cid]=(slot,up);offer.current[cid]=(slot,up)
            offer.resolved=True;offer.reason='';return
        alt='SKIP' if verb==Verb.SKIP else None
        if verb==Verb.CHOOSE_OPTION and a[A.SRC_TABLE]==Table.OPTIONS:
            o=f.table(Table.OPTIONS)[a[A.SRC_ROW]]
            if o[O.KIND]==OptionKind.CARD_REWARD_ALT:alt=self.label('card_reward_alt',o[O.KEY_ID])
        if alt in ('SKIP','SACRIFICE'):
            offer.resolved=True;offer.reason=''
            if alt=='SACRIFICE':self.audit['declined_cards_for_sacrifice']+=1
        elif alt=='REROLL':
            self.audit['reroll_screens']+=1;offer.reroll=True;offer.resolved=False
        else:
            offer.reason='alternative_'+str(alt or verb.name);offer.resolved=False
