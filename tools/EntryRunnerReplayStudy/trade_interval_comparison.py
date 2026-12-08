"""Conservative interval accounting, separate from any entry/exit policy.

Exact entry identity is not the same as capturing a move. Overlap is reported
without allocating one replacement winner repeatedly to multiple old trades.
It does not prove two entries had the same causal setup.
"""


def overlapping_intervals(before,after):
    nodes=[('before',t) for t in before]+[('after',t) for t in after]
    parent=list(range(len(nodes)))
    def root(i):
        while parent[i]!=i:parent[i]=parent[parent[i]];i=parent[i]
        return i
    for i,(arm,a) in enumerate(nodes):
        for j,(other,b) in enumerate(nodes[:i]):
            if arm==other or a['contract']!=b['contract'] or a['side']!=b['side']:continue
            if max(a['entryAt'],b['entryAt'])<min(a['exitAt'],b['exitAt']):parent[root(i)]=root(j)
    groups={}
    for i,(arm,t) in enumerate(nodes):groups.setdefault(root(i),dict(before=[],after=[]))[arm].append(t)
    output=[]
    for group in groups.values():
        old=group['before'];new=group['after']
        old_wins=sum(t['referenceNetPnl'] for t in old if t['referenceNetPnl']>0)
        new_wins=sum(t['referenceNetPnl'] for t in new if t['referenceNetPnl']>0)
        output.append(dict(referenceTrades=old,candidateTrades=new,
            referenceNetPnl=sum(t['referenceNetPnl'] for t in old),candidateNetPnl=sum(t['referenceNetPnl'] for t in new),
            referenceWinningCash=old_wins,candidateWinningCash=new_wins,
            winnerCashShortfall=max(0,old_wins-new_wins),
            scope='Overlapping same-contract/same-side intervals, not proof of the same causal setup'))
    return output
