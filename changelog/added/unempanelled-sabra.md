Core: When a child workflow completes as cancelled with details, the parent's `ChildWorkflowFailureException` now has an inner `CanceledFailureException` whose `Details` carry them.
