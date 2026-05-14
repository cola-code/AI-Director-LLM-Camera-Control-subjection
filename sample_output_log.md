# Sample Demo Output Log

## Case 1

Prompt:

拍得像悬疑片开场一样，有一点不安和压迫感

Generated Action:

[
  {
    "MovementType": "SuspensePreset",
    "SubjectName": "主角A",
    "Duration": 3.0,
    "Intensity": 0.8,
    "ApplyComposition": true,
    "LookAtOffsetY": 1.4
  }
]

Manual Validation:

| Check Item | Result |
|---|---|
| JSON generated | Passed |
| Action enqueued | Passed |
| Subject found | Passed |
| Camera executed | Passed |
| Motion stable | Needs improvement |
| Semantic match | 4/5 |

---

## Case 2

Prompt:

先给一个全景，然后慢慢推近主角A

Generated Actions:

[
  {
    "MovementType": "WideShot",
    "SubjectName": "全场",
    "Duration": 2.0,
    "Intensity": 0.4,
    "ApplyComposition": true,
    "LookAtOffsetY": 1.6
  },
  {
    "MovementType": "Push",
    "SubjectName": "主角A",
    "Duration": 2.5,
    "Intensity": 0.6,
    "ApplyComposition": false,
    "LookAtOffsetY": 1.6
  }
]

Manual Validation:

| Check Item | Result |
|---|---|
| JSON generated | Passed |
| Multi-action sequence | Passed |
| Queue execution | Passed |
| Subject binding | Passed |
| Semantic match | 5/5 |
