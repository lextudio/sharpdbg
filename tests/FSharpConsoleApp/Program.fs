module Program

let describe (shapes: int list) =
    let mutable count = shapes.Length
    let mutable total = 0
    for shape in shapes do
        total <- total + shape
        System.Console.WriteLine(shape)
    count <- count + 1
    System.Console.WriteLine(total)
    count

[<EntryPoint>]
let main _ = if describe [ 5; 7; 9 ] = 4 then 0 else 1
