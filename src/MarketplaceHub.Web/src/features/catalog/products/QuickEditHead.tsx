// The window's head with the product's main picture at the left (owner, 17 Dec 2026); pressed, the picture is enlarged (the panel's image preview).
export function QuickEditHead({ image, crumb, title, model, onEnlarge }: { image: string; crumb: string; title: string; model?: string; onEnlarge: () => void }) {
  return <div className="rr-qe-head"><button type="button" className="rr-qe-thumb" aria-label="Ürün görselini büyüt" onClick={onEnlarge}><img src={image} alt="" /></button>
    <div><div className="rr-crumb">{crumb}</div><h2 title={title}>{title}</h2>{model && <p>{model}</p>}</div></div>
}
