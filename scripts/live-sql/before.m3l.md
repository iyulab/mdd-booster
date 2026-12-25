# Namespace: live

## Phase ::enum
- open "Open"
- waiting "Waiting"
- done "Done"

## Customer
- id: identifier @pk @generated
- code: string(20) @not_null @unique
- name: string(100) @not_null

## Issue
- id: identifier @pk @generated
- customer_id: identifier @reference(Customer) @not_null
- title: string(200) @not_null @index
- phase: Phase = "open"
- serial: string(20)? @unique
- worked: decimal(8,2) = 0
- price: decimal(12,2) = 0

### Computed
- amount: decimal(18,2) @computed("worked * price")
