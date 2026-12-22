import { createContext } from 'react'

// The tabs drawn from the sales report still hold the previous period's or platform's figures while the new one is read.
export const StaleSalesContext = createContext(false)
