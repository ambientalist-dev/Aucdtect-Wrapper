#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
# -*- coding: utf-8 -*-
"""Prevent a NameError in the per-track auCDtect progress callback."""
from __future__ import annotations

import ast
import pathlib
import sys


def _find_function(tree: ast.AST, name: str) -> ast.FunctionDef:
    found = [node for node in ast.walk(tree)
             if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef))
             and node.name == name]
    if len(found) != 1:
        raise AssertionError(f"expected exactly one {name}() definition, found {len(found)}")
    return found[0]


def main() -> int:
    root = pathlib.Path(__file__).resolve().parents[1]
    source_path = pathlib.Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else root / "aw_batch.py"
    tree = ast.parse(source_path.read_text(encoding="utf-8"), filename=str(source_path))
    process = _find_function(tree, "process_single_track")

    # decode_share must be assigned directly in process_single_track's scope.
    # An assignment inside prepare_track (a sibling nested function) is not
    # visible to this function, even though both functions share an outer scope.
    assignments = []
    for statement in process.body:
        if isinstance(statement, ast.Assign):
            if any(isinstance(target, ast.Name) and target.id == "decode_share"
                   for target in statement.targets):
                assignments.append(statement)
        elif isinstance(statement, ast.AnnAssign):
            if isinstance(statement.target, ast.Name) and statement.target.id == "decode_share":
                assignments.append(statement)

    loads = [node for node in ast.walk(process)
             if isinstance(node, ast.Name) and node.id == "decode_share"
             and isinstance(node.ctx, ast.Load)]
    if not assignments:
        raise AssertionError(
            "process_single_track() references decode_share in its auCDtect callback "
            "but does not assign it in the same local scope"
        )
    if not loads:
        raise AssertionError("process_single_track() no longer reads decode_share")
    if min(n.lineno for n in assignments) >= min(n.lineno for n in loads):
        raise AssertionError("decode_share is assigned after its first use")

    print("decode_share scope: OK (process_single_track local assignment precedes callback use)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
