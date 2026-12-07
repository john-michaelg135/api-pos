# Probe anomaly models

The API loads the newest `iforest_*.json` here (or in `PROBE_ANOMALY_MODEL_DIR`) and ships the files in this folder
with the published app. Train one with `python -m ml.probe_anomaly.train_iforest` from the api-pos folder; see
`PROBE-ANOMALY-ALERTS.md`. With no artifact, rules and statistics still raise alerts.

The weekly workflow `.github/workflows/probe-model-training.yml` commits new artifacts here as
`chore(probe): publish anomaly model iforest_…`. To roll back, revert that commit (don't add an old file under a new
name): the API always loads the newest file by name. See "Rollback" in `PROBE-ANOMALY-ALERTS.md`.
