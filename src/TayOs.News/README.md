# News stores

Read an opened user's stores through `user.News`. The News owner link creates the stores
from `user.Data` and binds followed sources as keyed entries. Legacy pane and agent
registrations forward to the scope's user; refresh and digest jobs use `JobContext.User`.

Use `ReadFeedAsync` or `ReadFeedsAsync` in a long-lived scope. They rebind the feed entries
when the source token changes, releasing the previous hosts and any resources their feed
links registered with `RegisterForDispose`. Unsaved previews are released after the read
and do not use stored RSS state.
