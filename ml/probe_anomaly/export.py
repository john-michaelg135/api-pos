"""
Writes a fitted Isolation Forest and its scaler as plain JSON that the C# detector reads
(Applications/Probe/Anomaly/ProbeIsolationForest.cs), and scores from that JSON the same way, so the
trainer can prove the export reproduces scikit-learn before anything is saved.

How scikit-learn 1.7 scores (sklearn/ensemble/_iforest.py):
    x32       = float32((x - scaler.mean_) / scaler.scale_)
    leaf      = walk each tree: left when x32[feature] <= threshold (float64)
    depths   += decision_path_length[leaf] + average_path_length(n_node_samples[leaf]) - 1.0   (tree by tree)
    score     = -(2 ** -(depths / (n_trees * average_path_length(max_samples))))
    decision  = score - offset_
The per-leaf term is stored ready-made, so the C# side only walks trees and adds.
"""

from __future__ import annotations

import numpy as np
from sklearn.ensemble._iforest import _average_path_length


def forest_to_json(model, scaler) -> dict:
    if model._max_features != scaler.n_features_in_:
        raise ValueError("Only forests that use every feature can be exported.")
    trees = []
    for tree_idx, estimator in enumerate(model.estimators_):
        t = estimator.tree_
        leaf_terms = model._decision_path_lengths[tree_idx] + model._average_path_length_per_tree[tree_idx] - 1.0
        trees.append({
            "left": t.children_left.tolist(),
            "right": t.children_right.tolist(),
            "feature": t.feature.tolist(),
            "threshold": [float(v) for v in t.threshold],
            "leaf": [float(v) for v in leaf_terms],
        })
    denominator = len(model.estimators_) * float(_average_path_length([model._max_samples])[0])
    return {
        "scaler": {"mean": [float(v) for v in scaler.mean_], "scale": [float(v) for v in scaler.scale_]},
        "forest": {
            "offset": float(model.offset_),
            "max_samples": int(model._max_samples),
            "denominator": denominator,
            "trees": trees,
        },
    }


def decision_from_json(entry: dict, X: np.ndarray) -> np.ndarray:
    """decision_function, worked out from the exported JSON only."""
    scaler, forest = entry["scaler"], entry["forest"]
    Xs = ((np.asarray(X, dtype=float) - np.asarray(scaler["mean"])) / np.asarray(scaler["scale"])).astype(np.float32)
    depths = np.zeros(len(Xs))
    for tree in forest["trees"]:
        left, right, feature, threshold, leaf = tree["left"], tree["right"], tree["feature"], tree["threshold"], tree["leaf"]
        for i, row in enumerate(Xs):
            node = 0
            while left[node] != -1:
                node = left[node] if float(row[feature[node]]) <= threshold[node] else right[node]
            depths[i] += leaf[node]
    denominator = forest["denominator"]
    scores = 2 ** (-(depths / denominator)) if denominator != 0 else np.ones_like(depths)
    return -scores - forest["offset"]
