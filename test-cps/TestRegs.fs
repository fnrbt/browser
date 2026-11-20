/// Registers of the hand-written LowIR programs of these tests. A test states no kind for its
/// registers: they are assumed tagged values (the code generator does not read kinds yet).
module TestRegs

open Js.IR.Types
open Js.IR.LowIR

/// Register `n`.
let r (n: int) : VReg = VReg.assumed n ValueKind.Value
/// Registers with these numbers.
let rs (ns: int list) : VReg list = List.map r ns
/// The parameter registers of an `n`-parameter function: 0 .. n-1.
let ps (n: int) : VReg list = List.init n r
/// The numbers of a set of registers (to compare an analysis result with expected numbers).
let ids (regs: Set<VReg>) : Set<int> = regs |> Set.map (fun v -> v.Id)
