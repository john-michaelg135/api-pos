# Probe anomaly models

The API loads the newest `iforest_*.json` here (or in `PROBE_ANOMALY_MODEL_DIR`) and ships the files in this folder
with the published app. Train one with `python -m ml.probe_anomaly.train_iforest` from the api-pos folder; see
`PROBE-ANOMALY-ALERTS.md`. With no artifact, rules and statistics still raise alerts.
