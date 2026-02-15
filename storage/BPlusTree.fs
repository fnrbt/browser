/// Immutable B+ tree with structural sharing.
/// Inserts/deletes produce new roots via path-copying; old roots remain valid.
/// Provides MVCC for free: readers hold old roots, writers create new ones.
module Storage.BPlusTree

/// B+ tree branching factor (max keys per node)
[<Literal>]
let Order = 64

/// Half order for split threshold
let private minKeys = Order / 2

type Node<'K, 'V> =
    | Leaf of keys: 'K array * values: 'V array * count: int
    | Internal of keys: 'K array * children: Node<'K, 'V> array * count: int
    // count = number of keys in the node

type BPlusTree<'K, 'V> = {
    Root: Node<'K, 'V> option
    Count: int
    Compare: 'K -> 'K -> int
}

let empty (compare: 'K -> 'K -> int) : BPlusTree<'K, 'V> =
    { Root = None; Count = 0; Compare = compare }

// =========================================================================
// Helpers
// =========================================================================

/// Binary search for position in sorted key array.
/// Returns index of first key >= target. Used for leaf node operations.
let private searchKeys (cmp: 'K -> 'K -> int) (keys: 'K array) (count: int) (target: 'K) : int =
    let mutable lo = 0
    let mutable hi = count - 1
    let mutable result = count
    while lo <= hi do
        let mid = lo + (hi - lo) / 2
        if cmp keys.[mid] target >= 0 then
            result <- mid
            hi <- mid - 1
        else
            lo <- mid + 1
    result

/// Binary search returning index of first key > target.
/// Used for internal node child selection: keys equal to a separator
/// belong in the right subtree (since leaf splits put the split key in the right leaf).
let private searchKeysUpper (cmp: 'K -> 'K -> int) (keys: 'K array) (count: int) (target: 'K) : int =
    let mutable lo = 0
    let mutable hi = count - 1
    let mutable result = count
    while lo <= hi do
        let mid = lo + (hi - lo) / 2
        if cmp keys.[mid] target > 0 then
            result <- mid
            hi <- mid - 1
        else
            lo <- mid + 1
    result

/// Insert into an array at position, shifting elements right.
let private arrayInsert (arr: 'T array) (count: int) (pos: int) (value: 'T) : 'T array =
    let newArr = Array.zeroCreate (count + 1)
    if pos > 0 then System.Array.Copy(arr, 0, newArr, 0, pos)
    newArr.[pos] <- value
    if pos < count then System.Array.Copy(arr, pos, newArr, pos + 1, count - pos)
    newArr

/// Remove from an array at position, shifting elements left.
let private arrayRemove (arr: 'T array) (count: int) (pos: int) : 'T array =
    let newArr = Array.zeroCreate (max 1 (count - 1))
    if pos > 0 then System.Array.Copy(arr, 0, newArr, 0, pos)
    if pos < count - 1 then System.Array.Copy(arr, pos + 1, newArr, pos, count - 1 - pos)
    newArr

// =========================================================================
// Insert
// =========================================================================

/// Result of inserting into a node
type private InsertResult<'K, 'V> =
    | Updated of Node<'K, 'V>
    | Split of left: Node<'K, 'V> * splitKey: 'K * right: Node<'K, 'V>

let rec private insertNode (cmp: 'K -> 'K -> int) (key: 'K) (value: 'V) (node: Node<'K, 'V>) : InsertResult<'K, 'V> =
    match node with
    | Leaf(keys, values, count) ->
        let pos = searchKeys cmp keys count key
        // Check for duplicate key (update in place)
        if pos < count && cmp keys.[pos] key = 0 then
            let newValues = Array.copy values
            newValues.[pos] <- value
            Updated(Leaf(keys, newValues, count))
        else
            // Insert new key-value
            let newKeys = arrayInsert keys count pos key
            let newValues = arrayInsert values count pos value
            let newCount = count + 1
            if newCount <= Order then
                Updated(Leaf(newKeys, newValues, newCount))
            else
                // Split: left gets first half, right gets second half
                let mid = newCount / 2
                let leftKeys = Array.init mid (fun i -> newKeys.[i])
                let leftValues = Array.init mid (fun i -> newValues.[i])
                let rightCount = newCount - mid
                let rightKeys = Array.init rightCount (fun i -> newKeys.[mid + i])
                let rightValues = Array.init rightCount (fun i -> newValues.[mid + i])
                Split(Leaf(leftKeys, leftValues, mid), rightKeys.[0], Leaf(rightKeys, rightValues, rightCount))

    | Internal(keys, children, count) ->
        // Find child to descend into (upper bound: equal keys go right)
        let childIdx = searchKeysUpper cmp keys count key
        let child = children.[childIdx]
        match insertNode cmp key value child with
        | Updated newChild ->
            let newChildren = Array.copy children
            newChildren.[childIdx] <- newChild
            Updated(Internal(keys, newChildren, count))
        | Split(left, splitKey, right) ->
            let newChildren = Array.copy children
            newChildren.[childIdx] <- left
            // Insert splitKey and right child
            let newKeys = arrayInsert keys count childIdx splitKey
            let newChildren2 = arrayInsert newChildren (count + 1) (childIdx + 1) right
            let newCount = count + 1
            if newCount <= Order then
                Updated(Internal(newKeys, newChildren2, newCount))
            else
                // Split internal node
                let mid = newCount / 2
                let promoteKey = newKeys.[mid]
                let leftKeys = Array.init mid (fun i -> newKeys.[i])
                let leftChildren = Array.init (mid + 1) (fun i -> newChildren2.[i])
                let rightKeyCount = newCount - mid - 1
                let rightKeys = Array.init rightKeyCount (fun i -> newKeys.[mid + 1 + i])
                let rightChildren = Array.init (rightKeyCount + 1) (fun i -> newChildren2.[mid + 1 + i])
                Split(Internal(leftKeys, leftChildren, mid), promoteKey, Internal(rightKeys, rightChildren, rightKeyCount))

/// Insert a key-value pair. Returns a new tree; the original is unchanged.
let insert (key: 'K) (value: 'V) (tree: BPlusTree<'K, 'V>) : BPlusTree<'K, 'V> =
    match tree.Root with
    | None ->
        let keys = [| key |]
        let values = [| value |]
        { tree with Root = Some(Leaf(keys, values, 1)); Count = 1 }
    | Some root ->
        let isUpdate =
            // Check if key exists (for count tracking)
            let rec find node =
                match node with
                | Leaf(keys, _, count) ->
                    let pos = searchKeys tree.Compare keys count key
                    pos < count && tree.Compare keys.[pos] key = 0
                | Internal(keys, children, count) ->
                    let idx = searchKeysUpper tree.Compare keys count key
                    find children.[idx]
            find root
        match insertNode tree.Compare key value root with
        | Updated newRoot ->
            { tree with Root = Some newRoot; Count = if isUpdate then tree.Count else tree.Count + 1 }
        | Split(left, splitKey, right) ->
            let newRoot = Internal([| splitKey |], [| left; right |], 1)
            { tree with Root = Some newRoot; Count = if isUpdate then tree.Count else tree.Count + 1 }

// =========================================================================
// Lookup
// =========================================================================

/// Find a value by key.
let tryFind (key: 'K) (tree: BPlusTree<'K, 'V>) : 'V option =
    let rec find (node: Node<'K, 'V>) =
        match node with
        | Leaf(keys, values, count) ->
            let pos = searchKeys tree.Compare keys count key
            if pos < count && tree.Compare keys.[pos] key = 0 then
                Some values.[pos]
            else
                None
        | Internal(keys, children, count) ->
            let idx = searchKeysUpper tree.Compare keys count key
            find children.[idx]
    match tree.Root with
    | None -> None
    | Some root -> find root

/// Update a value at key using a function. No-op if key not found.
let update (key: 'K) (f: 'V -> 'V) (tree: BPlusTree<'K, 'V>) : BPlusTree<'K, 'V> =
    match tryFind key tree with
    | Some v -> insert key (f v) tree
    | None -> tree

// =========================================================================
// Delete
// =========================================================================

/// Result of deleting from a node
type private DeleteResult<'K, 'V> =
    | Unchanged
    | Shrunk of Node<'K, 'V>
    | Underflow of Node<'K, 'V>  // Node has fewer than minKeys entries

let rec private deleteNode (cmp: 'K -> 'K -> int) (key: 'K) (node: Node<'K, 'V>) : DeleteResult<'K, 'V> =
    match node with
    | Leaf(keys, values, count) ->
        let pos = searchKeys cmp keys count key
        if pos >= count || cmp keys.[pos] key <> 0 then
            Unchanged  // Key not found
        else
            let newKeys = arrayRemove keys count pos
            let newValues = arrayRemove values count pos
            let newCount = count - 1
            if newCount = 0 then
                Underflow(Leaf(newKeys, newValues, newCount))
            elif newCount < minKeys then
                Underflow(Leaf(newKeys, newValues, newCount))
            else
                Shrunk(Leaf(newKeys, newValues, newCount))

    | Internal(keys, children, count) ->
        let childIdx = searchKeysUpper cmp keys count key
        match deleteNode cmp key children.[childIdx] with
        | Unchanged -> Unchanged
        | Shrunk newChild ->
            let newChildren = Array.copy children
            newChildren.[childIdx] <- newChild
            Shrunk(Internal(keys, newChildren, count))
        | Underflow newChild ->
            // Try to rebalance: borrow from sibling or merge
            let newChildren = Array.copy children
            newChildren.[childIdx] <- newChild
            rebalance cmp keys newChildren count childIdx

and private rebalance (cmp: 'K -> 'K -> int) (keys: 'K array) (children: Node<'K, 'V> array) (count: int) (childIdx: int) : DeleteResult<'K, 'V> =
    // Try borrowing from right sibling first
    if childIdx < count then
        match children.[childIdx + 1] with
        | Leaf(rKeys, rValues, rCount) when rCount > minKeys ->
            match children.[childIdx] with
            | Leaf(lKeys, lValues, lCount) ->
                // Borrow first entry from right sibling
                let newLKeys = Array.append (Array.init lCount (fun i -> lKeys.[i])) [| rKeys.[0] |]
                let newLValues = Array.append (Array.init lCount (fun i -> lValues.[i])) [| rValues.[0] |]
                let newRKeys = Array.init (rCount - 1) (fun i -> rKeys.[i + 1])
                let newRValues = Array.init (rCount - 1) (fun i -> rValues.[i + 1])
                let newKeys = Array.copy keys
                newKeys.[childIdx] <- newRKeys.[0]
                let newChildren = Array.copy children
                newChildren.[childIdx] <- Leaf(newLKeys, newLValues, lCount + 1)
                newChildren.[childIdx + 1] <- Leaf(newRKeys, newRValues, rCount - 1)
                Shrunk(Internal(newKeys, newChildren, count))
            | _ ->
                // Internal child borrowing
                mergeChildren cmp keys children count childIdx
        | Internal(rKeys, rChildren, rCount) when rCount > minKeys ->
            match children.[childIdx] with
            | Internal(lKeys, lChildren, lCount) ->
                // Borrow from right: pull separator down, push right's first key up
                let newLKeys = Array.append (Array.init lCount (fun i -> lKeys.[i])) [| keys.[childIdx] |]
                let newLChildren = Array.append (Array.init (lCount + 1) (fun i -> lChildren.[i])) [| rChildren.[0] |]
                let newRKeys = Array.init (rCount - 1) (fun i -> rKeys.[i + 1])
                let newRChildren = Array.init rCount (fun i -> rChildren.[i + 1])
                let newKeys = Array.copy keys
                newKeys.[childIdx] <- rKeys.[0]
                let newChildrenArr = Array.copy children
                newChildrenArr.[childIdx] <- Internal(newLKeys, newLChildren, lCount + 1)
                newChildrenArr.[childIdx + 1] <- Internal(newRKeys, newRChildren, rCount - 1)
                Shrunk(Internal(newKeys, newChildrenArr, count))
            | _ ->
                mergeChildren cmp keys children count childIdx
        | _ ->
            // Right sibling can't lend — try left or merge
            if childIdx > 0 then tryBorrowLeft cmp keys children count childIdx
            else mergeChildren cmp keys children count childIdx
    elif childIdx > 0 then
        tryBorrowLeft cmp keys children count childIdx
    else
        // Single child remaining
        Underflow(Internal(keys, children, count))

and private tryBorrowLeft (cmp: 'K -> 'K -> int) (keys: 'K array) (children: Node<'K, 'V> array) (count: int) (childIdx: int) : DeleteResult<'K, 'V> =
    match children.[childIdx - 1] with
    | Leaf(lKeys, lValues, lCount) when lCount > minKeys ->
        match children.[childIdx] with
        | Leaf(rKeys, rValues, rCount) ->
            // Borrow last entry from left sibling
            let borrowed = lCount - 1
            let newRKeys = arrayInsert rKeys rCount 0 lKeys.[borrowed]
            let newRValues = arrayInsert rValues rCount 0 lValues.[borrowed]
            let newLKeys = Array.init borrowed (fun i -> lKeys.[i])
            let newLValues = Array.init borrowed (fun i -> lValues.[i])
            let newKeys = Array.copy keys
            newKeys.[childIdx - 1] <- newRKeys.[0]
            let newChildren = Array.copy children
            newChildren.[childIdx - 1] <- Leaf(newLKeys, newLValues, borrowed)
            newChildren.[childIdx] <- Leaf(newRKeys, newRValues, rCount + 1)
            Shrunk(Internal(newKeys, newChildren, count))
        | _ ->
            mergeChildren cmp keys children count (childIdx - 1)
    | Internal(lKeys, lChildren, lCount) when lCount > minKeys ->
        match children.[childIdx] with
        | Internal(rKeys, rChildren, rCount) ->
            // Borrow from left: pull separator down, push left's last key up
            let newRKeys = arrayInsert rKeys rCount 0 keys.[childIdx - 1]
            let newRChildren = arrayInsert rChildren (rCount + 1) 0 lChildren.[lCount]
            let newLKeys = Array.init (lCount - 1) (fun i -> lKeys.[i])
            let newLChildren = Array.init lCount (fun i -> lChildren.[i])
            let newKeys = Array.copy keys
            newKeys.[childIdx - 1] <- lKeys.[lCount - 1]
            let newChildrenArr = Array.copy children
            newChildrenArr.[childIdx - 1] <- Internal(newLKeys, newLChildren, lCount - 1)
            newChildrenArr.[childIdx] <- Internal(newRKeys, newRChildren, rCount + 1)
            Shrunk(Internal(newKeys, newChildrenArr, count))
        | _ ->
            mergeChildren cmp keys children count (childIdx - 1)
    | _ ->
        mergeChildren cmp keys children count (childIdx - 1)

and private mergeChildren (_cmp: 'K -> 'K -> int) (keys: 'K array) (children: Node<'K, 'V> array) (count: int) (leftIdx: int) : DeleteResult<'K, 'V> =
    let rightIdx = leftIdx + 1
    let merged =
        match children.[leftIdx], children.[rightIdx] with
        | Leaf(lKeys, lValues, lCount), Leaf(rKeys, rValues, rCount) ->
            let totalCount = lCount + rCount
            let newKeys = Array.append (Array.init lCount (fun i -> lKeys.[i])) (Array.init rCount (fun i -> rKeys.[i]))
            let newValues = Array.append (Array.init lCount (fun i -> lValues.[i])) (Array.init rCount (fun i -> rValues.[i]))
            Leaf(newKeys, newValues, totalCount)
        | Internal(lKeys, lChildren, lCount), Internal(rKeys, rChildren, rCount) ->
            // Merge with separator key from parent
            let sepKey = keys.[leftIdx]
            let totalCount = lCount + 1 + rCount
            let newKeys = Array.init totalCount (fun i ->
                if i < lCount then lKeys.[i]
                elif i = lCount then sepKey
                else rKeys.[i - lCount - 1])
            let newChildren = Array.init (totalCount + 1) (fun i ->
                if i <= lCount then lChildren.[i]
                else rChildren.[i - lCount - 1])
            Internal(newKeys, newChildren, totalCount)
        | _ -> children.[leftIdx] // shouldn't happen

    // Remove the separator key and right child from parent
    let newKeys = arrayRemove keys count leftIdx
    let newChildren = arrayRemove children (count + 1) rightIdx
    let newChildren2 = Array.copy newChildren
    newChildren2.[leftIdx] <- merged
    let newCount = count - 1
    if newCount < minKeys then
        Underflow(Internal(newKeys, newChildren2, newCount))
    else
        Shrunk(Internal(newKeys, newChildren2, newCount))

/// Delete a key. Returns a new tree; the original is unchanged.
let delete (key: 'K) (tree: BPlusTree<'K, 'V>) : BPlusTree<'K, 'V> =
    match tree.Root with
    | None -> tree
    | Some root ->
        match deleteNode tree.Compare key root with
        | Unchanged -> tree
        | Shrunk newRoot ->
            { tree with Root = Some newRoot; Count = tree.Count - 1 }
        | Underflow newRoot ->
            // Root underflowed — if it's an internal node with 0 keys, promote its only child
            match newRoot with
            | Internal(_, children, 0) ->
                { tree with Root = Some children.[0]; Count = tree.Count - 1 }
            | Leaf(_, _, 0) ->
                { tree with Root = None; Count = 0 }
            | _ ->
                { tree with Root = Some newRoot; Count = tree.Count - 1 }

// =========================================================================
// Range queries
// =========================================================================

/// Iterate all key-value pairs in leaf order (ascending).
let rec private iterLeaves (node: Node<'K, 'V>) : (('K * 'V) seq) =
    seq {
        match node with
        | Leaf(keys, values, count) ->
            for i in 0 .. count - 1 do
                yield (keys.[i], values.[i])
        | Internal(_, children, count) ->
            for i in 0 .. count do
                yield! iterLeaves children.[i]
    }

/// Iterate all key-value pairs in reverse leaf order (descending).
let rec private iterLeavesReverse (node: Node<'K, 'V>) : (('K * 'V) seq) =
    seq {
        match node with
        | Leaf(keys, values, count) ->
            for i in count - 1 .. -1 .. 0 do
                yield (keys.[i], values.[i])
        | Internal(_, children, count) ->
            for i in count .. -1 .. 0 do
                yield! iterLeavesReverse children.[i]
    }

/// All key-value pairs in order.
let toSeq (tree: BPlusTree<'K, 'V>) : ('K * 'V) seq =
    match tree.Root with
    | None -> Seq.empty
    | Some root -> iterLeaves root

/// Range query: all pairs with lower <= key <= upper (bounds optional).
let range (lower: 'K option) (upper: 'K option) (tree: BPlusTree<'K, 'V>) : ('K * 'V) seq =
    match tree.Root with
    | None -> Seq.empty
    | Some root ->
        iterLeaves root
        |> Seq.filter (fun (k, _) ->
            let aboveLower = match lower with Some l -> tree.Compare k l >= 0 | None -> true
            let belowUpper = match upper with Some u -> tree.Compare k u <= 0 | None -> true
            aboveLower && belowUpper)

/// Reverse range query.
let rangeReverse (lower: 'K option) (upper: 'K option) (tree: BPlusTree<'K, 'V>) : ('K * 'V) seq =
    match tree.Root with
    | None -> Seq.empty
    | Some root ->
        iterLeavesReverse root
        |> Seq.filter (fun (k, _) ->
            let aboveLower = match lower with Some l -> tree.Compare k l >= 0 | None -> true
            let belowUpper = match upper with Some u -> tree.Compare k u <= 0 | None -> true
            aboveLower && belowUpper)
