# Hollow Night: scaffold report

Assembly: `Assembly-CSharp.dll`

## player
- `PlayerController` (MonoBehaviour): TakeDamage, Die

## enemy
- `Horror.AI.EnemyBase` (MonoBehaviour): AI tick suppressed on clients: Update
- `Horror.AI.StalkerAI` (EnemyBase > MonoBehaviour): AI tick suppressed on clients: Update, FixedUpdate

## interactable
- `Door` (MonoBehaviour): Open, Close, Unlock

## equipment
- `Flashlight` (MonoBehaviour): Toggle

## progression
- `SaveManager` (MonoBehaviour): SaveGame, LoadCheckpoint
- `Cutscene_Intro` (MonoBehaviour): Play
