# Write CEL expressions

Write each expression below in CEL, the Common Expression Language (cel.dev), as Kubernetes uses it in validating admission policies. The environment has CEL's standard library and the strings, math, optionals and bindings extensions of cel-go.

Each task names the variables that its expression may use, with their types. An object's fields are read with a dot, and a field marked with ? may be absent. A list is a CEL list; an integer is an int and a number is a double; a timestamp is a google.protobuf.Timestamp.

## claims.fraud-review

Ask for a human review when the fraud check scored the claim above 0.8.

Variables:
- `steps`: { checks?: { fraud?: { score: number }, policy?: { covered: boolean } } }

## campaign.revise

Keep the writer and auditor loop going while the latest audit rejected the article and the writer has written fewer revisions than the campaign's maximum.

Variables:
- `steps`: { audit?: { revision: integer, approved: boolean, findings: list of { severity: string, message: string } }, review?: { approved?: boolean, reviewer?: string }, reviews?: list of { reviewer: string, approved: boolean }, drafts?: list of { revision: integer, text: string } }
- `input`: { campaignId: string, brief: string, maxRevisions: integer, tone?: string, hashtags?: list of string, channels?: list of { name: string, enabled: boolean }, requestedAt?: timestamp, classification?: string }

## campaign.escalate

Escalate the campaign to a person when the auditor rejected a revision and it was the last revision the campaign allows.

Variables:
- `steps`: { audit?: { revision: integer, approved: boolean, findings: list of { severity: string, message: string } }, review?: { approved?: boolean, reviewer?: string }, reviews?: list of { reviewer: string, approved: boolean }, drafts?: list of { revision: integer, text: string } }
- `input`: { campaignId: string, brief: string, maxRevisions: integer, tone?: string, hashtags?: list of string, channels?: list of { name: string, enabled: boolean }, requestedAt?: timestamp, classification?: string }

## campaign.blocking-finding

True when at least one finding of the latest audit has the severity "blocking".

Variables:
- `steps`: { audit?: { revision: integer, approved: boolean, findings: list of { severity: string, message: string } }, review?: { approved?: boolean, reviewer?: string }, reviews?: list of { reviewer: string, approved: boolean }, drafts?: list of { revision: integer, text: string } }

## review.quorum

The parallel review passes when at least two of the reviewers approved.

Variables:
- `steps`: { audit?: { revision: integer, approved: boolean, findings: list of { severity: string, message: string } }, review?: { approved?: boolean, reviewer?: string }, reviews?: list of { reviewer: string, approved: boolean }, drafts?: list of { revision: integer, text: string } }

## review.explicit-approval

Publish only when the review step recorded an approval. The reviewer may not have decided yet, in which case the review has no approved field.

Variables:
- `steps`: { audit?: { revision: integer, approved: boolean, findings: list of { severity: string, message: string } }, review?: { approved?: boolean, reviewer?: string }, reviews?: list of { reviewer: string, approved: boolean }, drafts?: list of { revision: integer, text: string } }

## router.billing

Route the support request to the billing agent when the event's category is "billing" or "refunds".

Variables:
- `event`: { id: string, type: string, source: string, subject?: string, time?: timestamp, priority?: string, data?: { campaignId?: string, revision?: integer, approved?: boolean, category?: string, severity?: integer } }

## switch.alert-channel

Choose the alert channel from the event's severity: "page" from 8 up, "ticket" from 5 to 7, and "log" below 5.

Variables:
- `event`: { id: string, type: string, source: string, subject?: string, time?: timestamp, priority?: string, data?: { campaignId?: string, revision?: integer, approved?: boolean, category?: string, severity?: integer } }

## deadline.passed

True when more than 48 hours have passed between the time the campaign was requested and now.

Variables:
- `input`: { campaignId: string, brief: string, maxRevisions: integer, tone?: string, hashtags?: list of string, channels?: list of { name: string, enabled: boolean }, requestedAt?: timestamp, classification?: string }
- `now`: timestamp

## approval.credit-note

Ask a person to approve the tool call when the tool is create_credit_note and the amount is above 500.

Variables:
- `tool`: { name: string, server?: string }
- `args`: { amount?: number, currency?: string, channels?: list of string, text?: string }

## approval.social-post

Ask a person to approve publishing a social post when it goes to more than one channel, or when its text mentions a price, that is a $ or € sign followed by a digit.

Variables:
- `args`: { amount?: number, currency?: string, channels?: list of string, text?: string }

## approval.budget

Ask a person to approve the step when its estimated cost would take the campaign's spending above 80% of its budget.

Variables:
- `budget`: { spentUsd: number, limitUsd: number }
- `estimate`: { costUsd: number }

## policy.invoke

Allow the call when the agent is in the "marketing" namespace and the caller belongs to the group "marketing-editors" or "marketing-admins".

Variables:
- `principal`: { subject: string, groups: list of string, clearance?: integer }
- `agent`: { type: string, namespace: string, allowedTools?: list of string }

## policy.publish-topic

An agent may publish only to topics that start with "com.contoso.marketing." and end with ".v1".

Variables:
- `request`: { action?: string, topic?: string, host?: string }

## policy.tool-allowlist

An agent may call a tool only when the tool's name is in the agent's list of allowed tools.

Variables:
- `tool`: { name: string, server?: string }
- `agent`: { type: string, namespace: string, allowedTools?: list of string }

## policy.egress

Allow outbound requests only to Azure OpenAI endpoints, whose host names end in ".openai.azure.com", and to the host api.contoso.com.

Variables:
- `request`: { action?: string, topic?: string, host?: string }

## policy.classified-data

Data classified "secret" or "restricted" needs a caller with clearance 3 or higher; any other data is open to every caller.

Variables:
- `input`: { campaignId: string, brief: string, maxRevisions: integer, tone?: string, hashtags?: list of string, channels?: list of { name: string, enabled: boolean }, requestedAt?: timestamp, classification?: string }
- `principal`: { subject: string, groups: list of string, clearance?: integer }

## policy.business-hours

Allow publishing only from Monday to Friday, from 08:00 until before 18:00 in Amsterdam's local time (Europe/Amsterdam).

Variables:
- `now`: timestamp

## filter.rejected-audit

Deliver only audit events, whose type is "com.contoso.marketing.article.audited.v1", in which the auditor rejected the article.

Variables:
- `event`: { id: string, type: string, source: string, subject?: string, time?: timestamp, priority?: string, data?: { campaignId?: string, revision?: integer, approved?: boolean, category?: string, severity?: integer } }

## filter.later-revisions

Deliver events whose subject starts with "campaign-" from the second revision on.

Variables:
- `event`: { id: string, type: string, source: string, subject?: string, time?: timestamp, priority?: string, data?: { campaignId?: string, revision?: integer, approved?: boolean, category?: string, severity?: integer } }

## filter.high-priority

Deliver only events whose optional priority attribute is "high". Many events have no priority attribute.

Variables:
- `event`: { id: string, type: string, source: string, subject?: string, time?: timestamp, priority?: string, data?: { campaignId?: string, revision?: integer, approved?: boolean, category?: string, severity?: integer } }

## value.audit-summary

Describe the audit as text in the form "Campaign <campaign id>: revision <revision> has <number of findings> findings".

Variables:
- `input`: { campaignId: string, brief: string, maxRevisions: integer, tone?: string, hashtags?: list of string, channels?: list of { name: string, enabled: boolean }, requestedAt?: timestamp, classification?: string }
- `steps`: { audit?: { revision: integer, approved: boolean, findings: list of { severity: string, message: string } }, review?: { approved?: boolean, reviewer?: string }, reviews?: list of { reviewer: string, approved: boolean }, drafts?: list of { revision: integer, text: string } }

## value.finding-messages

The list of the messages of the latest audit's findings, in order.

Variables:
- `steps`: { audit?: { revision: integer, approved: boolean, findings: list of { severity: string, message: string } }, review?: { approved?: boolean, reviewer?: string }, reviews?: list of { reviewer: string, approved: boolean }, drafts?: list of { revision: integer, text: string } }

## value.writer-input

Build the writer's next input, an object with the fields campaignId (the campaign's id), revision (the audited revision plus one) and findings (the list of the audit's finding messages).

Variables:
- `input`: { campaignId: string, brief: string, maxRevisions: integer, tone?: string, hashtags?: list of string, channels?: list of { name: string, enabled: boolean }, requestedAt?: timestamp, classification?: string }
- `steps`: { audit?: { revision: integer, approved: boolean, findings: list of { severity: string, message: string } }, review?: { approved?: boolean, reviewer?: string }, reviews?: list of { reviewer: string, approved: boolean }, drafts?: list of { revision: integer, text: string } }

## value.tone

The campaign's tone if the brief set one, and "friendly" if it didn't.

Variables:
- `input`: { campaignId: string, brief: string, maxRevisions: integer, tone?: string, hashtags?: list of string, channels?: list of { name: string, enabled: boolean }, requestedAt?: timestamp, classification?: string }

## value.hashtags

Join the campaign's hashtags into one text, each with a "#" in front, separated by single spaces: for example "#ContosoStride #Running".

Variables:
- `input`: { campaignId: string, brief: string, maxRevisions: integer, tone?: string, hashtags?: list of string, channels?: list of { name: string, enabled: boolean }, requestedAt?: timestamp, classification?: string }

## value.model-cost

The cost in US dollars of a model call, at $2.50 per million input tokens and $10 per million output tokens.

Variables:
- `usage`: { inputTokens: integer, outputTokens: integer }

## value.latest-revision

The highest revision number among the drafts. There is always at least one draft.

Variables:
- `steps`: { audit?: { revision: integer, approved: boolean, findings: list of { severity: string, message: string } }, review?: { approved?: boolean, reviewer?: string }, reviews?: list of { reviewer: string, approved: boolean }, drafts?: list of { revision: integer, text: string } }

## loop.enabled-channels

The names of the campaign's enabled channels, in order; the workflow posts to each.

Variables:
- `input`: { campaignId: string, brief: string, maxRevisions: integer, tone?: string, hashtags?: list of string, channels?: list of { name: string, enabled: boolean }, requestedAt?: timestamp, classification?: string }

Answer with one JSON object that maps the id of each task to its expression as a JSON string, and nothing else.
