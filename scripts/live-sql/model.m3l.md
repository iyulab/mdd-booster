# Namespace: live

## Timestampable ::interface
- created_at: timestamp = now()
- updated_at: timestamp = now()

## TicketState ::enum
- open "Open"
- waiting "Waiting"
- done "Done"

## Customer(고객) : Timestampable
- id: identifier @pk @generated
- code: string(20) @not_null @unique
- name: string(100) @not_null "Display name"
- region: string(20)? @check("region NOT IN ('none', 'unknown') AND length(region) > 1")
- credit: decimal(12,2) = 0 @min(-500.5) @max(1000000)
- active: boolean = true
- deleted_at: timestamp?

### Rollup
- ticket_count: integer @rollup(Ticket.customer_id, count)
- open_count: integer @rollup(Ticket.customer_id, count, where: "state != 'done'")

## Ticket : Timestampable @renamed_from(Issue) @check("state <> 'done' OR hours > 0", name: "ck_ticket_done_hours")
- id: identifier @pk @generated
- customer_id: identifier @reference(Customer) @not_null
- parent_id: identifier? @reference(Ticket)!
- subject: string(200) @not_null @renamed_from(title)
- state: TicketState = "open" @index @renamed_from(phase)
- serial_no: string(20)? @unique @renamed_from(serial)
- due_on: date?
- hours: decimal(8,2) = 0 @renamed_from(worked) @check("hours BETWEEN 0 AND 1000")
- rate: decimal(12,2) = 0 @min(0) @renamed_from(price)
- body: text?

### Lookup
- customer_name: string @lookup(customer_id.name)
- parent_subject: string? @lookup(parent_id.subject)

### Rollup
- comment_count: integer @rollup(TicketComment.ticket_id, count)
- spent_hours: decimal(12,2) @rollup(TicketComment.ticket_id, sum(hours))

### Computed
- amount: decimal(18,2) @computed("hours * rate")

### Indexes
- @index(customer_id, state)

## TicketComment : Timestampable @check("NOT (hours = 0 AND text = '')", name: "ck_comment_says_something")
- id: identifier @pk @generated
- ticket_id: identifier @reference(Ticket) @not_null
- hours: decimal(8,2) = 0
- text: string(1000) @not_null
- @check("hours <= 24")

### Lookup
- ticket_subject: string @lookup(ticket_id.subject)
- customer_name: string @lookup(ticket_id.customer_id.name)

## OpenTickets ::view
### Source
- from: Ticket
- where: "Ticket.state != 'done'"

- id: identifier @from(Ticket.id)
- subject: string @from(Ticket.subject)
- due_on: date? @from(Ticket.due_on)
