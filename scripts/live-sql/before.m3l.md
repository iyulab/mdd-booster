# Namespace: live

## Customer
- id: identifier @pk @generated
- code: string(20) @not_null @unique
- name: string(100) @not_null

## Issue
- id: identifier @pk @generated
- customer_id: identifier @reference(Customer) @not_null
- title: string(200) @not_null @index
