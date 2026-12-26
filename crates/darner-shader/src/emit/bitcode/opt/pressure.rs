#![allow(dead_code)]
use std::collections::BTreeSet;
use std::ops::Range;

use super::*;

pub(super) const HALF_REG: usize = 2;

#[derive(Clone, Copy)]
pub(super) struct Use {
    pub block: usize,
    pub instruction: Option<u32>,
}

pub(super) struct Pressure {
    pub tree: Tree,
    pub defs: Vec<usize>,
    pub uses: Vec<Vec<Use>>,
    pub weights: Vec<usize>,
    pub live_in: Vec<BTreeSet<u32>>,
    pub spans: Vec<Vec<(usize, Range<usize>)>>,
    pub points: Vec<Vec<usize>>,
    pub peaks: Vec<usize>,
    pub peak: usize,
}

impl Pressure {
    pub fn new(m: &Module) -> Option<Self> {
        if m.blocks.is_empty() {
            return None;
        }
        let tree = m.dominator_tree();
        let n = m.blocks.len();
        let mut defs = vec![usize::MAX; m.insts.len()];
        let mut uses = vec![Vec::new(); m.insts.len()];
        for &b in &tree.order {
            for &i in m.blocks[b].phis.iter().chain(&m.blocks[b].body) {
                defs[i as usize] = b;
            }
        }

        let mut edge = vec![BTreeSet::new(); n];
        let mut local = vec![BTreeSet::new(); n];
        for &b in &tree.order {
            let block = &m.blocks[b];
            let mut note = |v, at: usize, instruction| {
                if let V::Inst(i) = v {
                    uses[i as usize].push(Use {
                        block: at,
                        instruction,
                    });
                    if defs[i as usize] != at {
                        local[at].insert(i);
                    }
                }
            };
            for &i in &block.body {
                for_each_operand(&m.insts[i as usize].op, |v| note(v, b, Some(i)));
            }
            if let Some(Term::CondBr(v, _, _)) = block.term {
                note(v, b, None);
            }
            for &i in &block.phis {
                if let Op::Phi(incoming) = &m.insts[i as usize].op {
                    for &(v, pred) in incoming {
                        if tree.idom[pred] != usize::MAX {
                            note(v, pred, None);
                            if let V::Inst(source) = v {
                                edge[pred].insert(source);
                            }
                        }
                    }
                }
            }
        }
        let mut live_in = local.clone();
        let mut live_out = edge.clone();
        loop {
            let mut changed = false;
            for &b in tree.order.iter().rev() {
                for &s in successors(m.blocks[b].term).iter() {
                    live_out[b].extend(&live_in[s]);
                }
                for &i in &live_out[b] {
                    if defs[i as usize] != b {
                        changed |= live_in[b].insert(i);
                    }
                }
            }
            if !changed {
                break;
            }
        }

        let weights: Vec<_> = m.insts.iter().map(|i| weight(m, i.ty)).collect();
        let mut spans = vec![Vec::new(); m.insts.len()];
        let mut peaks = vec![0; n];
        let mut points = vec![Vec::new(); n];
        let mut ends = vec![0; m.insts.len()];
        let mut touched = Vec::new();
        for &b in &tree.order {
            let block = &m.blocks[b];
            let last = block.body.len() + 1;
            let mut delta = vec![0isize; last + 1];
            let mut note = |v, end: usize| {
                if let V::Inst(i) = v {
                    let i = i as usize;
                    if ends[i] == 0 {
                        touched.push(i);
                    }
                    ends[i] = end.max(ends[i]);
                }
            };
            for &i in &live_out[b] {
                note(V::Inst(i), last);
            }
            if let Some(Term::CondBr(v, _, _)) = block.term {
                note(v, last);
            }
            for (at, &i) in block.body.iter().enumerate() {
                for_each_operand(&m.insts[i as usize].op, |v| note(v, at + 1));
            }
            let mut span = |i: usize, start: usize| {
                let end = std::mem::take(&mut ends[i]);
                if start < end {
                    let w = weights[i] as isize;
                    delta[start] += w;
                    delta[end] -= w;
                    spans[i].push((b, start..end));
                }
            };
            for (at, &i) in block.body.iter().enumerate() {
                span(i as usize, at + 1);
            }
            for i in touched.drain(..) {
                span(i, 0);
            }
            let mut sum = 0;
            points[b] = delta[..last]
                .iter()
                .map(|d| {
                    sum += d;
                    sum as usize
                })
                .collect();
            peaks[b] = *points[b].iter().max().unwrap();
        }
        let peak = *peaks.iter().max().unwrap();
        Some(Self {
            tree,
            defs,
            uses,
            weights,
            live_in,
            spans,
            points,
            peaks,
            peak,
        })
    }
}

pub(super) fn weight(m: &Module, ty: Ty) -> usize {
    match &m.types[ty.0 as usize] {
        TypeDef::Void | TypeDef::Int(1) | TypeDef::Func(..) => 0,
        TypeDef::Int(2..=16) => 1,
        TypeDef::Double | TypeDef::Int(33..) | TypeDef::Ptr(..) => 4,
        TypeDef::Float | TypeDef::Int(..) => HALF_REG,
        TypeDef::Struct(Some(name), _) if name == "dx.types.Handle" => HALF_REG,
        TypeDef::Struct(_, fields) => fields.iter().map(|&t| weight(m, t)).sum(),
        TypeDef::Array(n, element) | TypeDef::Vector(n, element) => *n as usize * weight(m, *element),
    }
}

pub(super) fn dominates(idom: &[usize], a: usize, mut b: usize) -> bool {
    while b != usize::MAX {
        if a == b {
            return true;
        }
        if idom[b] == b {
            break;
        }
        b = idom[b];
    }
    false
}

pub(super) fn natural_loops(tree: &Tree) -> Vec<Vec<bool>> {
    let mut loops = Vec::new();
    for &header in &tree.order {
        let mut work: Vec<_> = tree.preds[header]
            .iter()
            .copied()
            .filter(|&b| dominates(&tree.idom, header, b))
            .collect();
        if work.is_empty() {
            continue;
        }
        let mut body = vec![false; tree.preds.len()];
        body[header] = true;
        while let Some(b) = work.pop() {
            if !std::mem::replace(&mut body[b], true) {
                work.extend(&tree.preds[b]);
            }
        }
        loops.push(body);
    }
    loops
}
